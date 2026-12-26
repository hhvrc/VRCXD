using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.Options;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notifications.Webhooks;

/// <summary>A routing decision for one saved address. Replacing the encrypted address invalidates old batches.</summary>
public sealed record FeedDestination(string AccountId, Guid Id, string Revision, string[]? EventKinds, string Name, string Hint)
{
    public string? AccountFilters { get; init; }

    // Normalize in the shared kind order so a JSON key reorder is not a filter change.
    public static string Filters(NotificationSettings settings) => string.Join(',', NotificationKinds.For(NotificationChannels.Webhook)
        .Select(k => settings.Channels.GetValueOrDefault(NotificationChannels.Webhook)?.GetValueOrDefault(k.Key) ?? NotificationKinds.Default(k, NotificationChannels.Webhook)))
        // The favorite groups the webhook has of its own are part of its filter.
        + (settings.FavoriteGroups?.GetValueOrDefault(NotificationChannels.Webhook) is { } groups ? "|" + JsonSerializer.Serialize(groups.Order(StringComparer.Ordinal)) : "");

    public bool Accepts(string kind) => EventKinds is null || EventKinds.Contains(kind);

    internal static string Fingerprint(byte[] secret) => Convert.ToHexString(SHA256.HashData(secret));
}

/// <summary>The last message sent to an account's webhook and what came of it.</summary>
public sealed record WebhookDeliveryStatus(DateTimeOffset At, string Event, bool Delivered, string Result);

/// <summary>
/// An account's webhook as the API shows it. <see cref="Url"/> is the masked address
/// (<see cref="WebhookAddressPolicy.Mask"/>), empty when none is saved; the address itself never
/// leaves the server.
/// </summary>
public sealed record AccountWebhookView(bool Configured, bool Enabled, string Format, string Url, WebhookDeliveryStatus? LastDelivery, bool SessionAlerts = true, bool FeedNotifications = false,
    Guid? Id = null, string? Name = null, bool Legacy = false, string[]? EventKinds = null);

/// <summary>
/// What the settings page saves. A null <see cref="Url"/> keeps the saved address, an empty one
/// removes it. <see cref="SessionAlerts"/> and <see cref="FeedNotifications"/> say what the one
/// webhook carries; left out, each stays as it is.
/// </summary>
public sealed record AccountWebhookUpdate(bool Enabled, string? Format, string? Url, bool? SessionAlerts = null, bool? FeedNotifications = null,
    string? Name = null, string[]? EventKinds = null);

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
/// Each account's outbound destinations and their independent delivery results.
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
        return View(await db.AccountWebhooks.AsNoTracking().FirstOrDefaultAsync(w => w.AccountId == accountId && w.Legacy, cancellationToken));
    }

    public async Task<Result<AccountWebhookView[]>> ListAsync(string accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Accounts.AnyAsync(a => a.UserId == accountId, ct)) return AccountError.AccountNotFound;
        var rows = await db.AccountWebhooks.AsNoTracking().Where(w => w.AccountId == accountId)
            .OrderByDescending(w => w.Legacy).ThenBy(w => w.Name).ThenBy(w => w.Id).ToArrayAsync(ct);
        return rows.Select(View).ToArray();
    }

    public async Task<Problems.VrcxProblem?> DeleteAsync(string accountId, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.Id == id).ExecuteDeleteAsync(ct) == 0
            ? WebhookError.NotFound : null;
    }

    public async Task<Result<AccountWebhookView>> SaveAsync(string accountId, AccountWebhookUpdate update, CancellationToken cancellationToken,
        Guid? id = null, bool legacy = true)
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
        // Serialize address comparisons for this account so simultaneous creates cannot
        // save the same receiver twice. Protected addresses use randomized encryption.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var exists = db.Database.IsSqlite()
            ? await db.Accounts.AnyAsync(a => a.UserId == accountId, cancellationToken)
            : await db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM accounts WHERE user_id = {accountId} FOR UPDATE").AnyAsync(cancellationToken);
        if (!exists)
            return AccountError.AccountNotFound;
        var rows = await db.AccountWebhooks.Where(w => w.AccountId == accountId).ToListAsync(cancellationToken);
        var row = rows.SingleOrDefault(w => legacy ? w.Legacy : w.Id == id);
        if (id is not null && row is null) return WebhookError.NotFound;
        if (!legacy)
        {
            if (string.IsNullOrWhiteSpace(update.Name) || update.Name.Trim().Length > 100 ||
                update.EventKinds?.Any(k => k is null || !NotificationKinds.ByKey.TryGetValue(k, out var kind) || kind.WristOnly) == true)
                return WebhookError.InvalidSettings;
            if (url is null && (update.Url is not null || row?.UrlSecret is null)) return WebhookError.InvalidUrl("Enter a webhook address");
        }
        if (url is not null && rows.Any(w => w != row && w.UrlSecret is not null && SameAddress(w.UrlSecret, url)))
            return WebhookError.Duplicate;
        if (row is null)
        {
            row = new AccountWebhook { AccountId = accountId, Format = format, Legacy = legacy };
            db.AccountWebhooks.Add(row);
        }
        if (!legacy)
        {
            row.Name = update.Name!.Trim();
            row.EventKinds = update.EventKinds?.Distinct().Order(StringComparer.Ordinal).ToArray();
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
        await transaction.CommitAsync(cancellationToken);
        return View(row);
    }

    private bool SameAddress(byte[] secret, Uri url)
    {
        try
        {
            var saved = new Uri(Encoding.UTF8.GetString(_protector.Unprotect(secret)));
            return Uri.Compare(saved, url, UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.Ordinal) == 0;
        }
        catch (CryptographicException)
        {
            // Saving again after losing the keys must replace the unreadable credential.
            return false;
        }
    }

    /// <summary>The "send test" button: one message to the saved address, whether or not the switch is on.</summary>
    public async Task<Result<WebhookDeliveryStatus>> TestAsync(string accountId, CancellationToken cancellationToken, Guid? id = null)
    {
        string? name;
        AccountWebhook? target;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => new { a.User.DisplayName }).FirstOrDefaultAsync(cancellationToken);
            if (account is null) return AccountError.AccountNotFound;
            name = account.DisplayName;
            target = await db.AccountWebhooks.AsNoTracking().FirstOrDefaultAsync(w => w.AccountId == accountId &&
                (id == null ? w.Legacy : w.Id == id), cancellationToken);
            if (target is null && id is not null) return WebhookError.NotFound;
            if (target?.UrlSecret is null) return WebhookError.NotConfigured;
        }
        var now = time.GetUtcNow();
        var message = new WebhookMessage(TestEvent, "VRCXD test message",
            "This webhook works. VRCXD posts here what is switched on for it: when this account's VRChat session is lost and the server cannot bring it back by itself (and again when it is back), and the notifications its webhook column lets through.",
            WebhookSeverity.Info, now)
        {
            Fields = [new WebhookField("Account", name)],
        };
        // The account exists, so nothing sent means there is no address to send to.
        if (await DeliverAsync(target, message, purpose: null, cancellationToken) is { } status) return status;
        return WebhookError.NotConfigured;
    }

    // A slow receiver should not serialize unrelated posts. Bound simultaneous
    // outbound attempts across the singleton's feed, session and test callers.
    private readonly SemaphoreSlim _slots = new(8);

    public async Task DeliverSessionAsync(string accountId, WebhookMessage message, WebhookPurpose purpose, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var destinations = await db.AccountWebhooks.AsNoTracking().Where(w => w.AccountId == accountId &&
            (purpose == WebhookPurpose.SessionRecovered ? w.RecoveryOwed : w.Enabled && w.SessionAlerts && w.UrlSecret != null))
            .ToListAsync(ct);
        await Task.WhenAll(destinations.Select(row => DeliverAsync(row, message, purpose, ct)));
    }

    public async Task<ILookup<string, FeedDestination>> CarryingFeedNotificationsAsync(IReadOnlyCollection<string> accountIds, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AccountWebhooks.AsNoTracking()
            .Where(w => accountIds.Contains(w.AccountId) && w.Enabled && w.FeedNotifications && w.UrlSecret != null)
            .Select(w => new { w.AccountId, w.Id, w.UrlSecret, w.EventKinds, w.Name, w.UrlHint }).ToListAsync(cancellationToken);
        return rows.ToLookup(w => w.AccountId, w => new FeedDestination(w.AccountId, w.Id,
            FeedDestination.Fingerprint(w.UrlSecret!), w.EventKinds, w.Name, w.UrlHint ?? ""), StringComparer.Ordinal);
    }

    public async Task<WebhookDeliveryStatus?> DeliverFeedAsync(FeedDestination destination, WebhookMessage message, CancellationToken ct, Action? starting = null)
    {
        await _slots.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var current = await db.AccountWebhooks.AsNoTracking().Where(w => w.AccountId == destination.AccountId && w.Id == destination.Id)
                .Select(w => new { Row = w, w.Account.NotificationSettings }).SingleOrDefaultAsync(ct);
            if (current is null || (destination.AccountFilters is not null &&
                FeedDestination.Filters(current.NotificationSettings ?? NotificationKinds.Defaults()) != destination.AccountFilters)) return null;
            var row = current.Row;
            // A coalesced message can include overflow from several kinds. Discard
            // the whole batch if the filter changed while it waited.
            if (row.UrlSecret is null || !row.Enabled || !row.FeedNotifications ||
                FeedDestination.Fingerprint(row.UrlSecret) != destination.Revision ||
                !SameKinds(row.EventKinds, destination.EventKinds)) return null;
            starting?.Invoke();
            return await SendAsync(row, message, WebhookPurpose.FeedNotification, ct);
        }
        finally { _slots.Release(); }
    }

    internal static bool SameKinds(string[]? left, string[]? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right);

    private async Task<WebhookDeliveryStatus?> DeliverAsync(AccountWebhook row, WebhookMessage message, WebhookPurpose? purpose, CancellationToken ct)
    {
        var immediate = _slots.Wait(0, ct);
        if (!immediate) await _slots.WaitAsync(ct);
        try
        {
            if (!immediate)
            {
                // A receiver can be removed, replaced or disabled while all senders are busy.
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var current = await db.AccountWebhooks.AsNoTracking().SingleOrDefaultAsync(w =>
                    w.AccountId == row.AccountId && w.Id == row.Id && w.UrlSecret == row.UrlSecret, ct);
                if (current is null) return null;
                row = current;
            }
            return await SendAsync(row, message, purpose, ct);
        }
        finally { _slots.Release(); }
    }

    private async Task<WebhookDeliveryStatus?> SendAsync(AccountWebhook row, WebhookMessage message, WebhookPurpose? purpose, CancellationToken cancellationToken)
    {
        var accountId = row.AccountId;
        try
        {
            if (row.UrlSecret is null) return null;
            if (purpose == WebhookPurpose.SessionRecovered)
            {
                // Claim the recovery for the same receiver that accepted the loss, even
                // if it has since been disabled and the recovery should be discarded.
                if (!row.RecoveryOwed) return null;
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                if (await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.Id == row.Id && w.UrlSecret == row.UrlSecret && w.RecoveryOwed)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.RecoveryOwed, false), cancellationToken) == 0) return null;
            }
            var carried = purpose switch
            {
                null => true,
                WebhookPurpose.SessionLost or WebhookPurpose.SessionRecovered => row.Enabled && row.SessionAlerts,
                WebhookPurpose.FeedNotification => row.Enabled && row.FeedNotifications,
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
                await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.Id == row.Id && w.UrlSecret == row.UrlSecret).ExecuteUpdateAsync(s => s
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
        : new AccountWebhookView(row.UrlSecret is not null, row.Enabled, row.Format, row.UrlHint ?? "", LastDelivery(row.LastDeliveryAt, row.LastDeliveryEvent, row.LastDeliveryOk, row.LastDeliveryResult), row.SessionAlerts, row.FeedNotifications,
            row.Id, row.Name, row.Legacy, row.EventKinds);

    /// <summary>The stored columns as a status, null when nothing was ever sent.</summary>
    public static WebhookDeliveryStatus? LastDelivery(DateTimeOffset? at, string? @event, bool? delivered, string? result) =>
        at is { } sentAt ? new WebhookDeliveryStatus(sentAt, @event ?? "", delivered ?? false, result ?? "") : null;
}
