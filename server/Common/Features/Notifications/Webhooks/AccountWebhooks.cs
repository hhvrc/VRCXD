using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Options;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notifications.Webhooks;

/// <summary>A routing decision for one saved address. Replacing the encrypted address invalidates old batches.</summary>
public sealed record FeedDestination(string AccountId, string Revision)
{
    internal static string Fingerprint(byte[] secret) => Convert.ToHexString(SHA256.HashData(secret));
}

/// <summary>The last message sent to an account's webhook and what came of it.</summary>
public sealed record WebhookDeliveryStatus(DateTimeOffset At, string Event, bool Delivered, string Result);

/// <summary>
/// An account's webhook as the API shows it. <see cref="Url"/> is the masked address
/// (<see cref="WebhookAddressPolicy.Mask"/>), empty when none is saved; the address itself never
/// leaves the server.
/// </summary>
public sealed record AccountWebhookView(bool Configured, bool Enabled, string Format, string Url, WebhookDeliveryStatus? LastDelivery, bool SessionAlerts = true, bool FeedNotifications = false);

/// <summary>
/// What the settings page saves. A null <see cref="Url"/> keeps the saved address, an empty one
/// removes it. <see cref="SessionAlerts"/> and <see cref="FeedNotifications"/> say what the one
/// webhook carries; left out, each stays as it is.
/// </summary>
public sealed record AccountWebhookUpdate(bool Enabled, string? Format, string? Url, bool? SessionAlerts = null, bool? FeedNotifications = null);

/// <summary>What a message to an account's webhook is for: each kind has its own switch on the webhook.</summary>
public enum WebhookPurpose
{
    /// <summary>A lost session or its return (<c>SessionAlerts</c>).</summary>
    SessionLost,
    SessionRecovered,
    /// <summary>A notification the router let through to the webhook channel.</summary>
    FeedNotification,
}

/// <summary>
/// Each account's outbound webhook: its settings, and sending a <see cref="WebhookMessage"/> to it.
/// What is worth a message is decided elsewhere (<c>SessionAlerts</c> for a lost session, the
/// notification router for feed notifications); this only knows where an account's messages go
/// and which of the two the owner switched on.
/// </summary>
public sealed class AccountWebhooks(
    IDbContextFactory<VrcxContext> dbFactory, IDataProtectionProvider protection, WebhookSender sender, WebhookOptions options, TimeProvider time, ILogger<AccountWebhooks> logger)
{
    public const string TestEvent = "test";

    // The address is a credential for the receiver, so it is stored as the saved passwords are:
    // encrypted with the server's Data Protection keys, which are kept outside the database.
    private readonly IDataProtector _protector = protection.CreateProtector("VRCX.Webhooks");

    public async Task<Result<AccountWebhookView>> GetAsync(string accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Accounts.AnyAsync(a => a.UserId == accountId, cancellationToken)) return AccountError.AccountNotFound;
        return View(await db.AccountWebhooks.AsNoTracking().FirstOrDefaultAsync(w => w.AccountId == accountId, cancellationToken));
    }

    public async Task<Result<AccountWebhookView>> SaveAsync(string accountId, AccountWebhookUpdate update, CancellationToken cancellationToken)
    {
        var format = update.Format ?? WebhookFormats.Discord;
        if (!WebhookFormats.IsKnown(format)) return WebhookError.UnknownFormat;
        Uri? url = null;
        if (!string.IsNullOrWhiteSpace(update.Url))
        {
            switch (WebhookAddressPolicy.Parse(update.Url, options.AllowPrivateAddresses))
            {
                case Problems.VrcxProblem problem: return problem;
                case Uri parsed: url = parsed; break;
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Accounts.AnyAsync(a => a.UserId == accountId, cancellationToken)) return AccountError.AccountNotFound;
        var row = await db.AccountWebhooks.FirstOrDefaultAsync(w => w.AccountId == accountId, cancellationToken);
        if (row is null)
        {
            row = new AccountWebhook { AccountId = accountId, Format = format };
            db.AccountWebhooks.Add(row);
        }
        row.Format = format;
        row.Enabled = update.Enabled;
        if (update.SessionAlerts is { } sessionAlerts) row.SessionAlerts = sessionAlerts;
        if (update.FeedNotifications is { } feedNotifications) row.FeedNotifications = feedNotifications;
        var keepAddress = url is not null && row.UrlSecret is not null && SameAddress(row.UrlSecret, url);
        if (!keepAddress && update.Url is not null && row.UrlSecret is not null)
        {
            // A loss post can finish between reading the old address and saving its
            // replacement. Clear its receipt even if the flag was false when read.
            row.RecoveryOwed = false;
            db.Entry(row).Property(w => w.RecoveryOwed).IsModified = true;
            row.LastDeliveryAt = null;
            db.Entry(row).Property(w => w.LastDeliveryAt).IsModified = true;
            row.LastDeliveryEvent = null;
            row.LastDeliveryOk = false;
            row.LastDeliveryResult = null;
        }
        if (!keepAddress && url is not null)
        {
            row.UrlSecret = _protector.Protect(Encoding.UTF8.GetBytes(url.AbsoluteUri));
            row.UrlHint = WebhookAddressPolicy.Mask(url);
        }
        else if (url is null && update.Url is not null)
        {
            row.UrlSecret = null;
            row.UrlHint = null;
        }
        await db.SaveChangesAsync(cancellationToken);
        return View(row);
    }

    private bool SameAddress(byte[] secret, Uri url)
    {
        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(secret)) == url.AbsoluteUri;
        }
        catch (CryptographicException)
        {
            // Saving again after losing the keys must replace the unreadable credential.
            return false;
        }
    }

    /// <summary>The "send test" button: one message to the saved address, whether or not the switch is on.</summary>
    public async Task<Result<WebhookDeliveryStatus>> TestAsync(string accountId, CancellationToken cancellationToken)
    {
        string? name;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => new { a.User.DisplayName }).FirstOrDefaultAsync(cancellationToken);
            if (account is null) return AccountError.AccountNotFound;
            name = account.DisplayName;
        }
        var now = time.GetUtcNow();
        var message = new WebhookMessage(TestEvent, "VRCXD test message",
            "This webhook works. VRCXD posts here what is switched on for it: when this account's VRChat session is lost and the server cannot bring it back by itself (and again when it is back), and the notifications its webhook column lets through.",
            WebhookSeverity.Info, now)
        {
            Fields = [new WebhookField("Account", name)],
        };
        // The account exists, so nothing sent means there is no address to send to.
        if (await DeliverAsync(accountId, message, purpose: null, cancellationToken) is { } status) return status;
        return WebhookError.NotConfigured;
    }

    /// <summary>
    /// Sends the message to the account's webhook and records what came of it. Null when there is
    /// nowhere to send it: no address, the webhook is off, or it does not carry messages of this
    /// <paramref name="purpose"/>. Never throws.
    /// </summary>
    public Task<WebhookDeliveryStatus?> DeliverAsync(string accountId, WebhookMessage message, WebhookPurpose purpose, CancellationToken cancellationToken) =>
        DeliverAsync(accountId, message, (WebhookPurpose?)purpose, cancellationToken);

    /// <summary>Which of these accounts have a webhook a feed notification would be posted to right now, so the router need not queue one that would be dropped.</summary>
    public async Task<Dictionary<string, FeedDestination>> CarryingFeedNotificationsAsync(IReadOnlyCollection<string> accountIds, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.AccountWebhooks.AsNoTracking()
            .Where(w => accountIds.Contains(w.AccountId) && w.Enabled && w.FeedNotifications && w.UrlSecret != null)
            .Select(w => new { w.AccountId, w.UrlSecret })
            .ToDictionaryAsync(w => w.AccountId, w => new FeedDestination(w.AccountId, FeedDestination.Fingerprint(w.UrlSecret!)), StringComparer.Ordinal, cancellationToken);
    }

    public Task<WebhookDeliveryStatus?> DeliverFeedAsync(FeedDestination destination, WebhookMessage message, CancellationToken cancellationToken) =>
        DeliverAsync(destination.AccountId, message, WebhookPurpose.FeedNotification, cancellationToken, destination.Revision);

    /// <summary>A null purpose is the test message, which is sent whatever is switched on.</summary>
    private async Task<WebhookDeliveryStatus?> DeliverAsync(string accountId, WebhookMessage message, WebhookPurpose? purpose, CancellationToken cancellationToken, string? revision = null)
    {
        try
        {
            AccountWebhook? row;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
                row = await db.AccountWebhooks.AsNoTracking().FirstOrDefaultAsync(w => w.AccountId == accountId, cancellationToken);
            if (row?.UrlSecret is null) return null;
            if (purpose == WebhookPurpose.SessionRecovered)
            {
                // Claim the recovery for the same receiver that accepted the loss, even
                // if it has since been disabled and the recovery should be discarded.
                if (!row.RecoveryOwed) return null;
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                if (await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.UrlSecret == row.UrlSecret && w.RecoveryOwed)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.RecoveryOwed, false), cancellationToken) == 0) return null;
            }
            var carried = purpose switch
            {
                null => true,
                WebhookPurpose.SessionLost or WebhookPurpose.SessionRecovered => row.Enabled && row.SessionAlerts,
                WebhookPurpose.FeedNotification => row.Enabled && row.FeedNotifications && revision == FeedDestination.Fingerprint(row.UrlSecret),
                _ => false,
            };
            if (!carried) return null;

            WebhookDelivery delivery;
            try
            {
                var url = new Uri(Encoding.UTF8.GetString(_protector.Unprotect(row.UrlSecret)));
                delivery = await sender.SendAsync(url, row.Format, message, cancellationToken);
            }
            catch (CryptographicException)
            {
                // The keys are gone (a new keys directory): the address cannot be read again.
                logger.LogWarning("The webhook address of {AccountId} cannot be decrypted with the current keys; it has to be entered again", accountId);
                delivery = new WebhookDelivery(false, null, WebhookError.Unreadable.Title!, 0);
            }

            var status = new WebhookDeliveryStatus(time.GetUtcNow(), message.Event, delivery.Delivered, delivery.Result);
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                // A restart after recording a successful loss must not lose the recovery.
                var owesRecovery = purpose == WebhookPurpose.SessionLost && delivery.Delivered;
                await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.UrlSecret == row.UrlSecret).ExecuteUpdateAsync(s => s
                    .SetProperty(w => w.RecoveryOwed, w => owesRecovery || w.RecoveryOwed)
                    .SetProperty(w => w.LastDeliveryAt, status.At)
                    .SetProperty(w => w.LastDeliveryEvent, status.Event)
                    .SetProperty(w => w.LastDeliveryOk, status.Delivered)
                    .SetProperty(w => w.LastDeliveryResult, status.Result), cancellationToken);
            }
            return status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Sending the {Event} webhook for {AccountId} failed", message.Event, accountId);
            return new WebhookDeliveryStatus(time.GetUtcNow(), message.Event, false, "Sending failed unexpectedly");
        }
        catch (OperationCanceledException)
        {
            return new WebhookDeliveryStatus(time.GetUtcNow(), message.Event, false, "Cancelled");
        }
    }

    private static AccountWebhookView View(AccountWebhook? row) => row is null
        ? new AccountWebhookView(false, false, WebhookFormats.Discord, "", null)
        : new AccountWebhookView(row.UrlSecret is not null, row.Enabled, row.Format, row.UrlHint ?? "", LastDelivery(row.LastDeliveryAt, row.LastDeliveryEvent, row.LastDeliveryOk, row.LastDeliveryResult), row.SessionAlerts, row.FeedNotifications);

    /// <summary>The stored columns as a status, null when nothing was ever sent.</summary>
    public static WebhookDeliveryStatus? LastDelivery(DateTimeOffset? at, string? @event, bool? delivered, string? result) =>
        at is { } sentAt ? new WebhookDeliveryStatus(sentAt, @event ?? "", delivered ?? false, result ?? "") : null;
}
