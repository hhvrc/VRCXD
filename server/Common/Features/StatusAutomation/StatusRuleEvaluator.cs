using NodaTime;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.StatusAutomation;

/// <summary>What the rules are asked about: where the account is and who is there, as the server knows it.</summary>
public sealed record StatusRuleContext
{
    public bool GameRunning { get; init; }
    /// <summary>The instance's location tag; null when the account is in none.</summary>
    public string? Location { get; init; }
    public string? WorldId { get; init; }
    /// <summary>The instance type key of the original's Auto Status dialog; null outside an instance.</summary>
    public string? InstanceType { get; init; }
    public string? GroupId { get; init; }
    /// <summary>Everyone in the instance, the account included.</summary>
    public int Players { get; init; }
    public int Friends { get; init; }
    /// <summary>Who is in the instance, by user id.</summary>
    public IReadOnlySet<string> PresentUserIds { get; init; } = new HashSet<string>();
    /// <summary>The favorite friend groups with a friend in the instance, by key.</summary>
    public IReadOnlySet<string> PresentFriendGroups { get; init; } = new HashSet<string>();
    /// <summary>The favorite world groups the instance's world is in, by key.</summary>
    public IReadOnlySet<string> WorldGroups { get; init; } = new HashSet<string>();
}

/// <summary>A field a rule claimed, and which rule.</summary>
public sealed record StatusClaim(string Value, string RuleId, string RuleName);

/// <summary>The invite-request auto-reply a rule claimed, and which rule.</summary>
public sealed record StatusFlagClaim(bool Value, string RuleId, string RuleName);

/// <summary>What became of one rule: <see cref="StatusRuleOutcome"/>, the conditions that failed and the fields it claimed.</summary>
public sealed record StatusRuleTrace(string Id, string List, string Outcome, IReadOnlyList<string> Failed, IReadOnlyList<string> Claimed);

public static class StatusRuleOutcome
{
    public const string Disabled = "disabled";
    /// <summary>An earlier matching rule said stop.</summary>
    public const string NotReached = "notReached";
    public const string Failed = "failed";
    public const string Matched = "matched";
}

/// <summary>The fields the rules claim at one moment, and why: every rule in the order it was asked.</summary>
public sealed record StatusRuleEvaluation
{
    public StatusClaim? Status { get; init; }
    public StatusClaim? StatusDescription { get; init; }
    public StatusFlagClaim? InviteAutoReply { get; init; }
    public required IReadOnlyList<StatusRuleTrace> Rules { get; init; }
    /// <summary>The moment in the account's zone, "yyyy-MM-ddTHH:mm".</summary>
    public required string LocalTime { get; init; }
    /// <summary>0 (Sunday) to 6 (Saturday) in the account's zone.</summary>
    public required int Weekday { get; init; }
    /// <summary>The zone the windows were read in: the account's, or UTC when it has none.</summary>
    public required string TimeZone { get; init; }
}

/// <summary>
/// The rule evaluation, with no IO: rules, a context and a moment in, claimed fields out. The lists
/// are asked in the order the settings give (context rules first unless told otherwise), each
/// sorted by priority. The first enabled rule whose conditions all hold claims each field it sets;
/// a later rule may claim what is still free, until a matching rule says stop.
/// </summary>
public static class StatusRuleEvaluator
{
    public const string TimeList = "time";
    public const string ContextList = "context";

    public static StatusRuleEvaluation Evaluate(StatusAutomationSettings settings, StatusRuleContext context, DateTimeOffset now)
    {
        var zone = Zone(settings.TimeZone) ?? DateTimeZone.Utc;
        // Read in the zone, so a window means the same wall-clock hours on a day the clocks change.
        var local = Instant.FromDateTimeOffset(now).InZone(zone).LocalDateTime;

        StatusClaim? status = null, description = null;
        StatusFlagClaim? inviteAutoReply = null;
        var traces = new List<StatusRuleTrace>();
        var stopped = false;

        var lists = settings.Order == StatusRuleOrder.TimeFirst
            ? new[] { (TimeList, settings.TimeRules), (ContextList, settings.ContextRules) }
            : new[] { (ContextList, settings.ContextRules), (TimeList, settings.TimeRules) };
        foreach (var (list, rules) in lists)
        {
            // OrderBy is stable: equal priorities keep the list's order.
            foreach (var rule in rules.OrderBy(r => r.Priority))
            {
                if (!rule.Enabled)
                {
                    traces.Add(new StatusRuleTrace(rule.Id, list, StatusRuleOutcome.Disabled, [], []));
                    continue;
                }
                if (stopped)
                {
                    traces.Add(new StatusRuleTrace(rule.Id, list, StatusRuleOutcome.NotReached, [], []));
                    continue;
                }
                var failed = Failed(rule.Conditions, context, local);
                if (failed.Count > 0)
                {
                    traces.Add(new StatusRuleTrace(rule.Id, list, StatusRuleOutcome.Failed, failed, []));
                    continue;
                }
                var claimed = new List<string>();
                if (rule.Status is { } s && status is null)
                {
                    status = new StatusClaim(s, rule.Id, rule.Name);
                    claimed.Add("status");
                }
                if (rule.StatusDescription is { } d && description is null)
                {
                    description = new StatusClaim(d, rule.Id, rule.Name);
                    claimed.Add("statusDescription");
                }
                if (rule.InviteAutoReply is { } reply && inviteAutoReply is null)
                {
                    inviteAutoReply = new StatusFlagClaim(reply, rule.Id, rule.Name);
                    claimed.Add("inviteAutoReply");
                }
                traces.Add(new StatusRuleTrace(rule.Id, list, StatusRuleOutcome.Matched, [], claimed));
                if (rule.StopProcessing) stopped = true;
            }
        }

        return new StatusRuleEvaluation
        {
            Status = status,
            StatusDescription = description,
            InviteAutoReply = inviteAutoReply,
            Rules = traces,
            LocalTime = $"{local.Year:D4}-{local.Month:D2}-{local.Day:D2}T{local.Hour:D2}:{local.Minute:D2}",
            Weekday = Weekday(local.DayOfWeek),
            TimeZone = zone.Id,
        };
    }

    /// <summary>The IANA zone of that id, from the tz database the server carries; null when there is none.</summary>
    public static DateTimeZone? Zone(string? id) => string.IsNullOrEmpty(id) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(id);

    /// <summary>"HH:mm" as minutes since midnight; null when it is not a time of day.</summary>
    public static int? Minutes(string? time)
    {
        if (time is not { Length: 5 } || time[2] != ':') return null;
        if (!int.TryParse(time.AsSpan(0, 2), System.Globalization.NumberStyles.None, null, out var hours) || hours > 23) return null;
        if (!int.TryParse(time.AsSpan(3, 2), System.Globalization.NumberStyles.None, null, out var minutes) || minutes > 59) return null;
        return hours * 60 + minutes;
    }

    private static int Weekday(IsoDayOfWeek day) => (int)day % 7;

    /// <summary>The conditions that do not hold, by their JSON names; empty when the rule matches.</summary>
    private static List<string> Failed(StatusRuleConditions c, StatusRuleContext context, LocalDateTime local)
    {
        var failed = new List<string>();

        var now = local.Hour * 60 + local.Minute;
        var (start, end) = (Minutes(c.TimeStart), Minutes(c.TimeEnd));
        // The day a window belongs to is the day it started on: after midnight that is yesterday.
        var day = local.Date;
        var inWindow = true;
        if (start is { } from && end is { } to && from != to)
        {
            if (from < to) inWindow = now >= from && now < to;
            else if (now < to) day = day.PlusDays(-1);
            else inWindow = now >= from;
        }
        if (!inWindow) failed.Add("time");
        else if (c.Weekdays.Length > 0 && !c.Weekdays.Contains(Weekday(day.DayOfWeek))) failed.Add("weekdays");

        if (c.GameRunning is { } running && running != context.GameRunning) failed.Add("gameRunning");

        var inInstance = context.Location is not null;
        if (c.InInstance is { } wanted && wanted != inInstance) failed.Add("inInstance");
        // What is asked about the instance cannot hold without one.
        if (c.InstanceTypes.Length > 0 && (!inInstance || !c.InstanceTypes.Contains(context.InstanceType))) failed.Add("instanceTypes");
        if (c.GroupIds.Length > 0 && (!inInstance || context.GroupId is null || !c.GroupIds.Contains(context.GroupId))) failed.Add("groupIds");
        if (c.MinPlayers is { } minPlayers && (!inInstance || context.Players < minPlayers)) failed.Add("minPlayers");
        if (c.MaxPlayers is { } maxPlayers && (!inInstance || context.Players > maxPlayers)) failed.Add("maxPlayers");
        if (c.MinFriends is { } minFriends && (!inInstance || context.Friends < minFriends)) failed.Add("minFriends");
        if (c.MaxFriends is { } maxFriends && (!inInstance || context.Friends > maxFriends)) failed.Add("maxFriends");
        if (c.FriendIds.Length > 0 && (!inInstance || !c.FriendIds.Any(context.PresentUserIds.Contains))) failed.Add("friendIds");
        if (c.FriendGroups.Length > 0 && (!inInstance || !c.FriendGroups.Any(context.PresentFriendGroups.Contains))) failed.Add("friendGroups");
        if (c.WorldGroups.Length > 0 && (!inInstance || !c.WorldGroups.Any(context.WorldGroups.Contains))) failed.Add("worldGroups");
        return failed;
    }
}

/// <summary>What one evaluation does to the account: the state to keep, and at most one write.</summary>
public sealed record StatusPlan(StatusAutomationState State, string? WriteStatus, string? WriteDescription)
{
    public bool Writes => WriteStatus is not null || WriteDescription is not null;
}

/// <summary>
/// What to write and what to remember, with no IO. A field a rule claims is held: the value it had
/// before is kept as the baseline, and put back when no rule claims the field any more. A held field
/// that no longer shows what the rules left there was changed by hand: that value is the new
/// baseline, everything held is let go, and the outcome the user overrode is not written again
/// until the rules ask for something else.
/// </summary>
public static class StatusPlanner
{
    public static StatusPlan Plan(StatusAutomationState state, string? targetStatus, string? targetDescription, string currentStatus, string currentDescription)
    {
        var outcome = Signature(targetStatus, targetDescription);
        if ((state.Status is { } s && s.Seen != currentStatus) || (state.Description is { } d && d.Seen != currentDescription))
            return new StatusPlan(new StatusAutomationState { Yielded = outcome, LastWriteAt = state.LastWriteAt }, null, null);

        if (state.Yielded is not null)
        {
            if (state.Yielded == outcome) return new StatusPlan(state, null, null);
            state = state with { Yielded = null };
        }

        var (status, writeStatus) = Field(state.Status, targetStatus, currentStatus);
        var (description, writeDescription) = Field(state.Description, targetDescription, currentDescription);
        return new StatusPlan(state with { Status = status, Description = description }, writeStatus, writeDescription);
    }

    private static (StatusHeldField? Held, string? Write) Field(StatusHeldField? held, string? target, string current)
    {
        if (target is null)
        {
            // Nothing claims it any more: what it was before goes back.
            if (held is null) return (null, null);
            return (null, held.Baseline != current ? held.Baseline : null);
        }
        if (held is null)
            return (new StatusHeldField { Sent = target, Seen = target, Baseline = current }, target != current ? target : null);
        // Already sent, and VRChat shows what it showed after: sending it again would change nothing.
        if (held.Sent == target) return (held, null);
        return (held with { Sent = target, Seen = target }, target != current ? target : null);
    }

    /// <summary>The claimed status and description as one value; null when neither is claimed.</summary>
    public static string? Signature(string? status, string? description) =>
        status is null && description is null ? null : $"{(status is null ? "-" : "s:" + status)}\n{(description is null ? "-" : "d:" + description)}";
}
