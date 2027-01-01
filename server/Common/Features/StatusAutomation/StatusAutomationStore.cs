using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Problems;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.StatusAutomation;

/// <summary>What the rules would do right now and why: the editor's live preview.</summary>
public sealed record StatusAutomationPreview
{
    public required StatusRuleEvaluation Evaluation { get; init; }
    public required StatusRuleContext Context { get; init; }
    /// <summary>The account's status and description as the server last saw them.</summary>
    public required string CurrentStatus { get; init; }
    public required string CurrentStatusDescription { get; init; }
    /// <summary>The saved rules are on and deciding the status.</summary>
    public required bool Active { get; init; }
    /// <summary>The status was changed by hand while a rule held it: the rules wait until they ask for something else.</summary>
    public required bool Overridden { get; init; }
    /// <summary>What goes back when no rule claims the field any more; null while the rules hold nothing.</summary>
    public string? BaselineStatus { get; init; }
    public string? BaselineStatusDescription { get; init; }
}

/// <summary>
/// The account's status rules as stored: read, validated and saved here, and previewed against
/// where the account is right now.
/// </summary>
public sealed class StatusAutomationStore(VrcxContext db, StatusAutomationReader reader, StatusAutomationRunner runner, TimeProvider time)
{
    public const int MaxRules = 32;
    public const int MaxNameLength = 64;
    /// <summary>VRChat's limit for a status description, which the original's inputs enforce too.</summary>
    public const int MaxDescriptionLength = 32;
    public const int MaxPicked = 50;
    public const int MaxCount = 1000;

    public static readonly string[] Statuses = ["join me", "active", "ask me", "busy"];
    public static readonly string[] InstanceTypes = ["public", "friends+", "friends", "invite+", "invite", "groupPublic", "groupPlus", "groupOnly"];

    public async Task<Result<StatusAutomationSettings>> GetAsync(string accountId, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null) return AccountError.AccountNotFound;
        return account.StatusAutomation;
    }

    /// <summary>Replaces the account's rules with <paramref name="body"/> when every rule is one the server accepts, and has them applied.</summary>
    public async Task<Result<StatusAutomationSettings>> SaveAsync(string accountId, StatusAutomationSettings body, CancellationToken ct)
    {
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null) return AccountError.AccountNotFound;
        var settings = Normalize(body);
        if (Validate(settings) is { } problem) return problem;
        account.StatusAutomation = settings;
        await db.SaveChangesAsync(ct);
        runner.SettingsChanged(accountId);
        return settings;
    }

    /// <summary>
    /// What <paramref name="draft"/> (or, without one, the saved rules) claims right now, rule by
    /// rule. Reads only what the server has stored; nothing is written and VRChat is not asked.
    /// </summary>
    public async Task<Result<StatusAutomationPreview>> PreviewAsync(string accountId, StatusAutomationSettings? draft, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null) return AccountError.AccountNotFound;
        var settings = account.StatusAutomation;
        if (draft is not null)
        {
            settings = Normalize(draft);
            if (Validate(settings) is { } problem) return problem;
        }
        var context = await reader.ContextAsync(db, accountId, settings, ct);
        var me = await db.Users.AsNoTracking().Where(u => u.Id == accountId).Select(u => new { u.Status, u.StatusDescription }).FirstOrDefaultAsync(ct);
        var state = account.StatusAutomationState;
        return new StatusAutomationPreview
        {
            Evaluation = StatusRuleEvaluator.Evaluate(settings, context, time.GetUtcNow()),
            Context = context,
            CurrentStatus = me?.Status ?? "",
            CurrentStatusDescription = me?.StatusDescription ?? "",
            Active = account.StatusAutomation.Enabled,
            Overridden = state.Yielded is not null,
            BaselineStatus = state.Status?.Baseline,
            BaselineStatusDescription = state.Description?.Baseline,
        };
    }

    /// <summary>The body with what JSON may leave null filled in and names trimmed, so the checks and the evaluation read plain values.</summary>
    public static StatusAutomationSettings Normalize(StatusAutomationSettings body) => body with
    {
        TimeZone = body.TimeZone?.Trim() ?? "",
        Order = body.Order ?? StatusRuleOrder.ContextFirst,
        TimeRules = [.. (body.TimeRules ?? []).Select(Normalize)],
        ContextRules = [.. (body.ContextRules ?? []).Select(Normalize)],
    };

    private static StatusRule Normalize(StatusRule rule)
    {
        var c = rule.Conditions ?? new StatusRuleConditions();
        return rule with
        {
            Id = rule.Id ?? "",
            Name = rule.Name?.Trim() ?? "",
            Conditions = c with
            {
                TimeStart = string.IsNullOrEmpty(c.TimeStart) ? null : c.TimeStart,
                TimeEnd = string.IsNullOrEmpty(c.TimeEnd) ? null : c.TimeEnd,
                Weekdays = [.. (c.Weekdays ?? []).Distinct().Order()],
                InstanceTypes = c.InstanceTypes ?? [],
                GroupIds = c.GroupIds ?? [],
                FriendIds = c.FriendIds ?? [],
                FriendGroups = c.FriendGroups ?? [],
                WorldGroups = c.WorldGroups ?? [],
            },
        };
    }

    /// <summary>Why the (normalized) settings cannot be stored; null when they can.</summary>
    public static VrcxProblem? Validate(StatusAutomationSettings s)
    {
        if (s.TimeZone.Length > 0 && StatusRuleEvaluator.Zone(s.TimeZone) is null)
            return StatusAutomationError.Invalid($"'{s.TimeZone}' is not a time zone the server knows");
        if (s.Order is not (StatusRuleOrder.ContextFirst or StatusRuleOrder.TimeFirst))
            return StatusAutomationError.Invalid("order must be contextFirst or timeFirst");
        if (s.TimeRules.Length > MaxRules || s.ContextRules.Length > MaxRules)
            return StatusAutomationError.Invalid($"a list holds at most {MaxRules} rules");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rule, timed) in s.TimeRules.Select(r => (r, true)).Concat(s.ContextRules.Select(r => (r, false))))
        {
            if (rule.Id.Length is 0 or > MaxNameLength) return StatusAutomationError.Invalid($"a rule needs an id of at most {MaxNameLength} characters");
            if (!ids.Add(rule.Id)) return StatusAutomationError.Invalid($"two rules share the id '{rule.Id}'");
            if (Check(rule, timed) is { } reason) return StatusAutomationError.Invalid($"rule '{(rule.Name.Length > 0 ? rule.Name : rule.Id)}': {reason}");
        }
        return null;
    }

    private static string? Check(StatusRule rule, bool timed)
    {
        if (rule.Name.Length > MaxNameLength) return $"the name is longer than {MaxNameLength} characters";
        if (rule.Status is null && rule.StatusDescription is null && rule.InviteAutoReply is null) return "it sets nothing";
        if (rule.Status is not null && !Statuses.Contains(rule.Status)) return $"'{rule.Status}' is not a status";
        if (rule.StatusDescription is { Length: > MaxDescriptionLength }) return $"the status description is longer than VRChat's {MaxDescriptionLength} characters";

        var c = rule.Conditions;
        if ((c.TimeStart is null) != (c.TimeEnd is null)) return "a time window needs both a start and an end";
        if (c.TimeStart is not null && (StatusRuleEvaluator.Minutes(c.TimeStart) is null || StatusRuleEvaluator.Minutes(c.TimeEnd) is null)) return "the time window's start and end must be HH:mm";
        if (c.Weekdays.Any(d => d is < 0 or > 6)) return "weekdays are 0 (Sunday) to 6 (Saturday)";
        if (c.InstanceTypes.Any(t => !InstanceTypes.Contains(t))) return "it names an instance type that does not exist";
        if (c.InstanceTypes.Length > InstanceTypes.Length || c.GroupIds.Length > MaxPicked || c.FriendIds.Length > MaxPicked || c.FriendGroups.Length > MaxPicked || c.WorldGroups.Length > MaxPicked)
            return $"a condition holds at most {MaxPicked} choices";
        if (c.GroupIds.Any(g => g is null || g.Length > MaxNameLength || !g.StartsWith("grp_", StringComparison.Ordinal))) return "a group condition holds something that is not a group id";
        if (c.FriendIds.Any(f => f is null || f.Length is 0 or > MaxNameLength)) return "a friend condition holds something that is not a user id";
        if (c.FriendGroups.Any(g => !IsGroupKey(g, FavoriteFriends.RemotePrefix))) return "a favorite friend group must be friend:<group> or local:<name>";
        if (c.WorldGroups.Any(g => !IsGroupKey(g, StatusAutomationReader.WorldPrefix))) return "a favorite world group must be world:<group> or local:<name>";
        foreach (var count in new[] { c.MinPlayers, c.MaxPlayers, c.MinFriends, c.MaxFriends })
            if (count is < 0 or > MaxCount) return $"a player or friend count must be 0 to {MaxCount}";
        if (c.MinPlayers > c.MaxPlayers) return "it asks for more players at least than at most";
        if (c.MinFriends > c.MaxFriends) return "it asks for more friends at least than at most";

        if (!timed) return null;
        if (c.TimeStart is null && c.Weekdays.Length == 0) return "a time rule needs a time window or weekdays";
        var asksContext = c.GameRunning is not null || c.InInstance is not null || c.InstanceTypes.Length > 0 || c.GroupIds.Length > 0
            || c.MinPlayers is not null || c.MaxPlayers is not null || c.MinFriends is not null || c.MaxFriends is not null
            || c.FriendIds.Length > 0 || c.FriendGroups.Length > 0 || c.WorldGroups.Length > 0;
        return asksContext ? "a time rule asks only about the time; what it asks about the game or the instance belongs in a context rule" : null;
    }

    private static bool IsGroupKey(string? key, string remotePrefix) =>
        key is { Length: <= 128 }
        && ((key.StartsWith(remotePrefix, StringComparison.Ordinal) && key.Length > remotePrefix.Length)
            || (key.StartsWith(FavoriteFriends.LocalPrefix, StringComparison.Ordinal) && key.Length > FavoriteFriends.LocalPrefix.Length));
}
