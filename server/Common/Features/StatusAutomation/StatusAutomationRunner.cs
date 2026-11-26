using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.StatusAutomation;

public enum StatusRunOutcome
{
    /// <summary>The rules are off, the account has no session, or its status is not one a rule could have set.</summary>
    Skipped,
    /// <summary>The status is what the rules ask for (or they ask for nothing): nothing was sent.</summary>
    Unchanged,
    /// <summary>A write is due but the last one is too recent; it is tried again once the spacing has passed.</summary>
    Deferred,
    /// <summary>The user changed the status by hand: that is the new baseline, and nothing was sent.</summary>
    Yielded,
    Written,
}

/// <summary>What one evaluation of an account did; the status and description are what was sent, when something was.</summary>
public sealed record StatusRunResult(string AccountId, StatusRunOutcome Outcome, string? Status = null, string? StatusDescription = null);

/// <summary>
/// Applies the status rules: evaluates an account when something that can change the outcome
/// happened, and sends the one PUT of the current user when the status or its description is not
/// what the rules ask for.
/// <para>
/// Nothing is evaluated on a timer of its own. What changes an outcome asks for an evaluation
/// (<see cref="Request"/>): the account's instance and who is in it, friendships and the account's
/// own status as the commits that change them report (<see cref="Changed"/>, from
/// <see cref="CurrentInstanceWriter"/>), the game starting or stopping, and a save of the rules.
/// The clock asks once a minute for the time rules (<see cref="TickAsync"/>). Requests gather in a
/// set, so a burst of joins is one evaluation.
/// </para>
/// <para>
/// Writes of one account are at least <see cref="MinWriteSpacing"/> apart: the original's auto
/// status runs every 3 seconds and sends at most one change each time
/// (legacy/src/stores/updateLoop.js, nextAutoStateChange), so that is the most often it ever
/// writes, and the rules write no more often.
/// </para>
/// </summary>
public sealed class StatusAutomationRunner(
    IDbContextFactory<VrcxContext> dbFactory,
    IAccountSessionManager sessions,
    VrchatStore store,
    ILiveEventBus bus,
    StatusAutomationReader reader,
    TimeProvider time,
    ILogger<StatusAutomationRunner> logger)
{
    /// <summary>The least time between two automated writes of one account: the original's auto status interval.</summary>
    public static readonly TimeSpan MinWriteSpacing = TimeSpan.FromSeconds(3);

    /// <summary>How long an account is left alone after VRChat failed a write, as the original port's auto status loop waits.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    /// <summary>What is remembered of an account between evaluations: whether its rules are on, and the instance it was last seen in.</summary>
    private sealed record Known(bool Enabled, bool Holding, string? Location);

    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal);
    /// <summary>Accounts to evaluate, with the moment before which there is no point (a deferred write).</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedAt = new(StringComparer.Ordinal);
    /// <summary>The account being evaluated on this flow: what its own saves report is not a reason to evaluate it again.</summary>
    private readonly AsyncLocal<string?> _evaluating = new();

    /// <summary>Accounts waiting for an evaluation, for tests.</summary>
    public IReadOnlyCollection<string> Pending => _pending.Keys.ToList();

    /// <summary>Something that can change the account's outcome happened. Costs nothing for an account whose rules are known to be off.</summary>
    public void Request(string? accountId)
    {
        if (string.IsNullOrEmpty(accountId) || _evaluating.Value == accountId) return;
        if (_known.TryGetValue(accountId, out var known) && known is { Enabled: false, Holding: false }) return;
        _pending.TryAdd(accountId, DateTimeOffset.MinValue);
    }

    /// <summary>The rules were saved: they are read again and applied.</summary>
    public void SettingsChanged(string accountId)
    {
        _known.TryRemove(accountId, out _);
        _failedAt.TryRemove(accountId, out _);
        _pending[accountId] = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// A commit changed something a player list shows. The accounts it can concern are asked again:
    /// those whose own stay, status or presence changed, those a friendship of which changed, and
    /// those last seen in an instance someone entered or left, by the game log or by VRChat's presence.
    /// </summary>
    internal void Changed(CurrentInstanceChanges changes)
    {
        if (changes.IsEmpty) return;
        foreach (var accountId in sessions.ActiveAccountIds)
        {
            _known.TryGetValue(accountId, out var known);
            if (known is { Enabled: false, Holding: false }) continue;
            if (changes.Everything || changes.Accounts.Contains(accountId) || changes.Users.Contains(accountId)
                || (known?.Location is { } location && (changes.Locations.Contains(location) || changes.PresenceLocations.Contains(location)))
                || changes.Kept.Any(k => k.AccountId == accountId))
                Request(accountId);
        }
    }

    /// <summary>Evaluates every account that was asked for and is due. Returns what each evaluation did.</summary>
    public async Task<IReadOnlyList<StatusRunResult>> RunPendingAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var results = new List<StatusRunResult>();
        foreach (var (accountId, notBefore) in _pending.ToArray())
        {
            if (notBefore > now) continue;
            _pending.TryRemove(new KeyValuePair<string, DateTimeOffset>(accountId, notBefore));
            results.Add(await EvaluateAsync(accountId, ct));
        }
        return results;
    }

    /// <summary>The minute's tick: every live account whose rules are on is evaluated, so a time window's start and end are noticed.</summary>
    public async Task<IReadOnlyList<StatusRunResult>> TickAsync(CancellationToken ct)
    {
        var results = new List<StatusRunResult>();
        foreach (var accountId in sessions.ActiveAccountIds)
        {
            if (_known.TryGetValue(accountId, out var known) && known is { Enabled: false, Holding: false }) continue;
            results.Add(await EvaluateAsync(accountId, ct));
        }
        return results;
    }

    /// <summary>
    /// Whether a rule says to answer invite requests right now: true or false when one claims it,
    /// null when the rules are off or none does and the account's own setting decides.
    /// </summary>
    public async Task<bool?> InviteAutoReplyAsync(string accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => a.StatusAutomation).FirstOrDefaultAsync(ct);
        if (settings is not { Enabled: true }) return null;
        if (!settings.TimeRules.Concat(settings.ContextRules).Any(r => r is { Enabled: true, InviteAutoReply: not null })) return null;
        var context = await reader.ContextAsync(db, accountId, settings, ct);
        return StatusRuleEvaluator.Evaluate(settings, context, time.GetUtcNow()).InviteAutoReply?.Value;
    }

    /// <summary>One evaluation of one account, and its write when one is due. Never throws for what VRChat answers.</summary>
    public async Task<StatusRunResult> EvaluateAsync(string accountId, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        _evaluating.Value = accountId;
        try
        {
            return await EvaluateCoreAsync(accountId, ct);
        }
        catch (VrchatUnauthorizedException)
        {
            // The session manager notices this on the account's own sync.
            return new StatusRunResult(accountId, StatusRunOutcome.Skipped);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _failedAt[accountId] = time.GetUtcNow();
            logger.LogWarning(ex, "Status rules for {Account} failed", accountId);
            return new StatusRunResult(accountId, StatusRunOutcome.Skipped);
        }
        finally
        {
            _evaluating.Value = null;
            gate.Release();
        }
    }

    private async Task<StatusRunResult> EvaluateCoreAsync(string accountId, CancellationToken ct)
    {
        var skipped = new StatusRunResult(accountId, StatusRunOutcome.Skipped);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null)
        {
            _known[accountId] = new Known(false, false, null);
            return skipped;
        }
        var settings = account.StatusAutomation;
        var state = account.StatusAutomationState;
        var holding = state.Status is not null || state.Description is not null || state.Yielded is not null;
        if (!settings.Enabled && !holding)
        {
            _known[accountId] = new Known(false, false, null);
            return skipped;
        }
        if (sessions.Get(accountId) is not { } client) return skipped;

        // Rules turned off while they hold a field claim nothing any more: what was there before goes back.
        string? targetStatus = null, targetDescription = null;
        string? location = null;
        if (settings.Enabled)
        {
            var context = await reader.ContextAsync(db, accountId, settings, ct);
            var evaluation = StatusRuleEvaluator.Evaluate(settings, context, time.GetUtcNow());
            (targetStatus, targetDescription, location) = (evaluation.Status?.Value, evaluation.StatusDescription?.Value, context.Location);
        }

        var me = await db.Users.FirstOrDefaultAsync(u => u.Id == accountId, ct);
        // A status that is none of the four is not the account's choice (a row another read left
        // as offline, say): nothing to compare with, and nothing to put back later.
        if (me is null || !StatusAutomationStore.Statuses.Contains(me.Status))
        {
            _known[accountId] = new Known(settings.Enabled, holding, location);
            return skipped;
        }

        var plan = StatusPlanner.Plan(state, targetStatus, targetDescription, me.Status, me.StatusDescription ?? "");
        var now = time.GetUtcNow();
        if (plan.Writes)
        {
            if (_failedAt.TryGetValue(accountId, out var failed) && now - failed < RetryAfterFailure) return Defer(failed + RetryAfterFailure);
            if (state.LastWriteAt is { } last && now - last < MinWriteSpacing) return Defer(last + MinWriteSpacing);

            // The stored status can lag, so VRChat has the last word before anything is written: a
            // change made in the game moments ago is the user's, not something to write over.
            var live = await client.GetCurrentUserAsync(ct);
            me = await store.UpsertCurrentUserAsync(db, live, ct);
            await db.SaveChangesAsync(ct);
            plan = StatusPlanner.Plan(state, targetStatus, targetDescription, me.Status, me.StatusDescription ?? "");
        }

        StatusRunResult result;
        if (plan.Writes)
        {
            var changes = new Dictionary<string, string>();
            if (plan.WriteStatus is { } status) changes["status"] = status;
            if (plan.WriteDescription is { } description) changes["statusDescription"] = description;
            var updated = await client.UpdateCurrentUserAsync(accountId, changes, ct);
            me = await store.UpsertCurrentUserAsync(db, updated, ct);
            // What VRChat answered is what a later look is compared with: it may have changed the text it was sent.
            account.StatusAutomationState = plan.State with
            {
                Status = plan.State.Status is { } heldStatus ? heldStatus with { Seen = me.Status } : null,
                Description = plan.State.Description is { } heldDescription ? heldDescription with { Seen = me.StatusDescription ?? "" } : null,
                LastWriteAt = now,
            };
            await db.SaveChangesAsync(ct);
            bus.Publish(LiveEvents.UserChanged(me, changes.Keys));
            logger.LogInformation("Status of {Account} changed by its rules: {Changes}", accountId, string.Join(", ", changes.Select(c => $"{c.Key}={c.Value}")));
            result = new StatusRunResult(accountId, StatusRunOutcome.Written, plan.WriteStatus, plan.WriteDescription);
        }
        else
        {
            // Held fields that no longer show what the rules left there: the user's own change.
            var yielded = (state.Status is { } heldStatus && heldStatus.Seen != me.Status) || (state.Description is { } heldDescription && heldDescription.Seen != (me.StatusDescription ?? ""));
            if (plan.State != state)
            {
                account.StatusAutomationState = plan.State;
                await db.SaveChangesAsync(ct);
            }
            result = new StatusRunResult(accountId, yielded ? StatusRunOutcome.Yielded : StatusRunOutcome.Unchanged);
        }

        var after = account.StatusAutomationState;
        _known[accountId] = new Known(settings.Enabled, after.Status is not null || after.Description is not null || after.Yielded is not null, location);
        return result;

        StatusRunResult Defer(DateTimeOffset until)
        {
            _known[accountId] = new Known(settings.Enabled, holding, location);
            _pending[accountId] = until;
            return new StatusRunResult(accountId, StatusRunOutcome.Deferred);
        }
    }
}
