using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Accounts;

/// <summary>Why a lost session is not back, as the account list and the webhook say it.</summary>
public static class SessionLostReason
{
    /// <summary>The automatic login got no answer about the password (VRChat down, no network, a rate limit); it is tried again.</summary>
    public const string AutoLoginFailed = "auto_login_failed";
    /// <summary>Three automatic logins within the hour already (the original's cap); it is tried again later.</summary>
    public const string AutoLoginPaused = "auto_login_paused";
    /// <summary>The automatic login has not answered within the grace.</summary>
    public const string AutoLoginPending = "auto_login_pending";
    public const string NeedsTwoFactor = "needs_two_factor";
    /// <summary>VRChat refused the saved password, which was removed.</summary>
    public const string PasswordRefused = "password_refused";
    public const string NoSavedPassword = "no_saved_password";
    /// <summary>The saved password is encrypted with the primary password, which the server does not have.</summary>
    public const string PrimaryPassword = "primary_password";

    public static string? Of(AutoLoginOutcome outcome) => outcome switch
    {
        AutoLoginOutcome.Failed => AutoLoginFailed,
        AutoLoginOutcome.TooManyAttempts => AutoLoginPaused,
        AutoLoginOutcome.NeedsTwoFactor => NeedsTwoFactor,
        AutoLoginOutcome.InvalidCredentials => PasswordRefused,
        AutoLoginOutcome.NoSavedCredentials => NoSavedPassword,
        AutoLoginOutcome.PrimaryPassword => PrimaryPassword,
        // Busy is someone's own login under way, and Success is no reason at all.
        AutoLoginOutcome.Busy or AutoLoginOutcome.Success => null,
        _ => AutoLoginFailed,
    };
}

/// <summary>
/// Keeps what the account list says about a lost session (why, how many automatic logins, when the
/// next is due) and tells the account's webhook, so the owner of a server nobody is looking at
/// hears that an account is no longer collected. The session manager only raises
/// <see cref="ISessionEvents"/>; what they mean for the owner is decided here.
/// </summary>
/// <remarks>
/// The rule for <c>session_lost</c>: a loss the first automatic login repairs is not reported. It
/// is reported as soon as an automatic login answers anything but success, or, while none has
/// answered, once <see cref="Grace"/> has passed since the loss. Each loss is reported once
/// (<see cref="Account.SessionLostAlertAt"/> is the claim, so a restart does not repeat it), and
/// <c>session_recovered</c> follows only a <c>session_lost</c> that was delivered.
/// </remarks>
public sealed class SessionAlerts(
    IDbContextFactory<VrcxContext> dbFactory, AccountWebhooks webhooks, TimeProvider time, ILogger<SessionAlerts> logger) : ISessionEvents, IDisposable
{
    public const string LostEvent = "session_lost";
    public const string RecoveredEvent = "session_recovered";

    /// <summary>How long a loss waits for its first automatic login to answer before it is reported anyway.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the wait for the grace looks at the clock. It asks the server's clock rather than
    /// sleeping the whole minute so the clock a test moves is the one that counts.
    /// </summary>
    private static readonly TimeSpan GracePoll = TimeSpan.FromMilliseconds(250);

    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private readonly HashSet<string> _watching = [];
    private readonly Dictionary<string, Task> _tails = [];

    public Task LostAsync(string accountId, DateTimeOffset lostAt, CancellationToken cancellationToken)
    {
        lock (_gate)
            if (!_watching.Add(accountId)) return Task.CompletedTask;
        var stopping = _stopping.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                DateTimeOffset? since = lostAt;
                while (since is { } at)
                {
                    for (var left = at + Grace - time.GetUtcNow(); left > TimeSpan.Zero; left = at + Grace - time.GetUtcNow())
                        await Task.Delay(left < GracePoll ? left : GracePoll, stopping);
                    if (await ClaimAlertAsync(accountId, pastGraceOnly: true, stopping))
                    {
                        Enqueue(accountId, ct => SendLostAsync(accountId, ct));
                        return;
                    }
                    // Not claimed: the session is back or already reported, or it was lost again
                    // meanwhile, and that later loss gets its own grace.
                    since = await LaterLossAsync(accountId, at, stopping);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Watching the lost session of {AccountId} failed", accountId);
            }
            finally
            {
                lock (_gate) _watching.Remove(accountId);
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task AutoLoginTriedAsync(string accountId, AutoLoginOutcome outcome, DateTimeOffset? nextAt, CancellationToken cancellationToken)
    {
        try
        {
            if (outcome == AutoLoginOutcome.Success) return;
            var reason = SessionLostReason.Of(outcome);
            // Only a login that went to VRChat counts as tried: not one that found another under
            // way, nor one the three-an-hour cap held back.
            var sent = outcome is not (AutoLoginOutcome.Busy or AutoLoginOutcome.TooManyAttempts or AutoLoginOutcome.NoSavedCredentials or AutoLoginOutcome.PrimaryPassword) ? 1 : 0;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                await db.Accounts.Where(a => a.UserId == accountId && !a.SessionValid && a.SessionLostAt != null).ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.SessionLostReason, a => reason ?? a.SessionLostReason)
                    .SetProperty(a => a.AutoLoginAttempts, a => a.AutoLoginAttempts + sent)
                    .SetProperty(a => a.NextAutoLoginAt, nextAt), cancellationToken);
            }
            if (reason is not null && await ClaimAlertAsync(accountId, pastGraceOnly: false, cancellationToken))
                Enqueue(accountId, ct => SendLostAsync(accountId, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Recording the automatic login of {AccountId} failed", accountId);
        }
    }

    public async Task RestoredAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            await ClearAsync(accountId, cancellationToken);
            // After whatever is still being sent for the loss, so a session_lost that is delivered
            // late is still followed by its session_recovered.
            Enqueue(accountId, ct => SendRecoveredAsync(accountId, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Recording the restored session of {AccountId} failed", accountId);
        }
    }

    public async Task LoggedOutAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            await ClearAsync(accountId, cancellationToken);
            // Logged out on purpose: a later login is not a recovery.
            Enqueue(accountId, async ct =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.RecoveryOwed).ExecuteUpdateAsync(s => s.SetProperty(w => w.RecoveryOwed, false), ct);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Recording the logout of {AccountId} failed", accountId);
        }
    }

    private async Task ClearAsync(string accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.UserId == accountId).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.SessionLostReason, (string?)null)
            .SetProperty(a => a.AutoLoginAttempts, 0)
            .SetProperty(a => a.NextAutoLoginAt, (DateTimeOffset?)null)
            .SetProperty(a => a.SessionLostAlertAt, (DateTimeOffset?)null), cancellationToken);
    }

    /// <summary>
    /// Takes the one report of the account's current loss: true for whoever gets there first, while
    /// the session is still lost. With <paramref name="pastGraceOnly"/>, only for a loss whose grace is over.
    /// </summary>
    private async Task<bool> ClaimAlertAsync(string accountId, bool pastGraceOnly, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        DateTimeOffset? lostBy = pastGraceOnly ? now - Grace : null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts
            .Where(a => a.UserId == accountId && !a.SessionValid && a.SessionLostAt != null && a.SessionLostAlertAt == null)
            .Where(a => lostBy == null || a.SessionLostAt <= lostBy)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.SessionLostAlertAt, now), cancellationToken) == 1;
    }

    /// <summary>When the account's unreported loss began, if that is later than the one already waited for.</summary>
    private async Task<DateTimeOffset?> LaterLossAsync(string accountId, DateTimeOffset waitedFor, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var lostAt = await db.Accounts.AsNoTracking()
            .Where(a => a.UserId == accountId && !a.SessionValid && a.SessionLostAlertAt == null)
            .Select(a => a.SessionLostAt).FirstOrDefaultAsync(cancellationToken);
        return lostAt > waitedFor ? lostAt : null;
    }

    private async Task SendLostAsync(string accountId, CancellationToken cancellationToken)
    {
        Account? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            account = await db.Accounts.AsNoTracking().Include(a => a.User).FirstOrDefaultAsync(a => a.UserId == accountId, cancellationToken);
        if (account is null) return;
        var reason = account.SessionLostReason ?? SessionLostReason.AutoLoginPending;
        var (why, toDo) = Explain(reason);
        List<WebhookField> fields = [new("Account", account.User.DisplayName), new("Reason", reason)];
        if (account.SessionLostAt is { } lostAt) fields.Add(new("Lost at", Utc(lostAt)));
        if (account.NextAutoLoginAt is { } nextAt) fields.Add(new("Next automatic login", Utc(nextAt)));
        var message = new WebhookMessage(LostEvent, $"VRCXD is no longer collecting {account.User.DisplayName}",
            $"VRChat ended the session of {account.User.DisplayName}, so nothing new is recorded for this account. {why} {toDo}",
            WebhookSeverity.Error, time.GetUtcNow())
        {
            Fields = fields,
        };
        if (await webhooks.DeliverAsync(accountId, message, WebhookPurpose.SessionAlert, cancellationToken) is not { Delivered: true }) return;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            await db.AccountWebhooks.Where(w => w.AccountId == accountId).ExecuteUpdateAsync(s => s.SetProperty(w => w.RecoveryOwed, true), cancellationToken);
    }

    private async Task SendRecoveredAsync(string accountId, CancellationToken cancellationToken)
    {
        string? name;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // Only after a session_lost that arrived: nobody wants "it is back" about a loss they never heard of.
            if (await db.AccountWebhooks.Where(w => w.AccountId == accountId && w.RecoveryOwed).ExecuteUpdateAsync(s => s.SetProperty(w => w.RecoveryOwed, false), cancellationToken) == 0) return;
            name = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => a.User.DisplayName).FirstOrDefaultAsync(cancellationToken);
        }
        if (name is null) return;
        var message = new WebhookMessage(RecoveredEvent, $"VRCXD is collecting {name} again",
            $"The VRChat session of {name} is back. Nothing was recorded for this account while it was gone.",
            WebhookSeverity.Success, time.GetUtcNow())
        {
            Fields = [new("Account", name)],
        };
        await webhooks.DeliverAsync(accountId, message, WebhookPurpose.SessionAlert, cancellationToken);
    }

    /// <summary>Why the session is not back and what the owner has to do, in plain words.</summary>
    public static (string Why, string ToDo) Explain(string reason) => reason switch
    {
        SessionLostReason.NeedsTwoFactor => (
            "The server tried to log in again with the saved password, but VRChat asks for a two-factor code, which only you can enter.",
            "Open VRCXD and log this account in again with the code."),
        SessionLostReason.PasswordRefused => (
            "The server tried to log in again, but VRChat refused the saved password, so it was removed.",
            "Open VRCXD and log this account in again with its current password."),
        SessionLostReason.NoSavedPassword => (
            "No password is saved for this account, so the server cannot log in again by itself.",
            "Open VRCXD and log this account in again. Tick \"save credentials\" there to let the server log in by itself next time."),
        SessionLostReason.PrimaryPassword => (
            "The saved password is locked with the primary password, so the server cannot log in again by itself.",
            "Open VRCXD and log this account in again."),
        SessionLostReason.AutoLoginPaused => (
            "The server already logged in automatically three times within the hour and waits before it tries again.",
            "Nothing to do if this passes; if it keeps happening, open VRCXD and log this account in again."),
        SessionLostReason.AutoLoginPending => (
            "The automatic login has not finished yet.",
            "Nothing to do if a message that it is back follows; otherwise open VRCXD and log this account in again."),
        _ => (
            "The automatic login could not reach VRChat or got no answer about the password. The server keeps trying.",
            "Nothing to do if VRChat is only down for a while; if this lasts, open VRCXD and log this account in again."),
    };

    private static string Utc(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs the account's webhook work one after another, in the order it was raised and off the
    /// caller: a delivery may take its retries, and a login must not wait for it.
    /// </summary>
    private void Enqueue(string accountId, Func<CancellationToken, Task> work)
    {
        var stopping = _stopping.Token;
        lock (_gate)
        {
            var previous = _tails.GetValueOrDefault(accountId, Task.CompletedTask);
            _tails[accountId] = Task.Run(async () =>
            {
                await previous;
                try
                {
                    await work(stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // Shutting down.
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Webhook work for {AccountId} failed", accountId);
                }
            }, CancellationToken.None);
        }
    }

    public void Dispose() => _stopping.Cancel();
}
