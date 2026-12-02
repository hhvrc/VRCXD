using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using VRCX.Common.Features.Activity;
using VRCX.Common.Problems;

namespace VRCX.API.Mcp;

// The social aggregates (Common/Features/Activity): each tool is one answer worked out in SQL,
// the same query the Activity page's endpoint serves. They read what is stored and never call
// VRChat. Every result carries a summary (the answer in a sentence) and caveats (what the stored
// data cannot know).
[McpServerToolType]
public sealed class ActivityTools(McpAccountResolver accounts, McpUserResolver resolver, ActivityQueries activity)
{
    private const string GameLogOnly = " Counted from the game log the VRCXD agent shipped from the account's PC: time it did not log is not counted, which is not the same as not spent.";
    private const string PresenceOnly = " Counted from the presence the server recorded while it was running and logged in.";

    [McpServerTool(Name = "get_copresence_summary", Title = "Time spent with people", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Who the account spent the most time with in a period: for each person, the time both were
        in the same instance (the overlap of their stays, not the other's whole stay), sharedDays
        (on how many of the user's days), encounters and lastSeenTogether, with isFriend. Answers
        "who do I hang out with most", "who did I play with last month", and with
        audience=nonFriends and orderBy=days "which strangers do I keep running into". One call
        ranks everyone; do not loop get_user over a list of people for this.
        """ + GameLogOnly)]
    public async Task<McpAggregate<CoPresenceResult>> GetCopresenceSummary(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Whose time to rank: everyone (default), friends, or nonFriends.")] string? audience = null,
        [Description("time (default, most time first) or days (most shared days first).")] string? orderBy = null,
        [Description("Only time in this world: a wrld_ id.")] string? worldId = null,
        [Description("People to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        var whom = ActivityQueries.ParseAudience(audience) ?? throw new McpException("`audience` must be everyone, friends or nonFriends.");
        var byDays = (orderBy ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "time" => false,
            "days" or "shareddays" => true,
            _ => throw new McpException("`orderBy` must be time or days."),
        };
        var world = string.IsNullOrWhiteSpace(worldId) ? null : McpLocations.RequireId(worldId, "wrld_", "worldId", "World ids come from get_game_sessions or get_my_activity.");
        return new McpAggregate<CoPresenceResult>(who, await activity.CoPresenceAsync(who.Id, window, whom, world, byDays, limit, cancellationToken));
    }

    [McpServerTool(Name = "get_fading_friends", Title = "Fading friends", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Friends the account saw less of: those whose time together in the period is below their
        time together in the period of the same length before it, largest drop first, with both
        numbers. A friend needs minimumPreviousMinutes in the earlier period to be listed, so a
        single chance meeting is not ranked. Answers "who have I been drifting away from".
        """ + GameLogOnly)]
    public async Task<McpAggregate<FadingFriendsResult>> GetFadingFriends(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d, compared with the 30 days before.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("The least time together in the earlier period, in minutes (default 60).")] int minimumPreviousMinutes = ActivityQueries.DefaultMinimumPreviousMinutes,
        [Description("Friends to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        return new McpAggregate<FadingFriendsResult>(who, await activity.FadingFriendsAsync(who.Id, window, minimumPreviousMinutes, limit, cancellationToken));
    }

    [McpServerTool(Name = "get_best_time_to_play", Title = "Best time to play", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        When the account's friends are online: for each hour of the user's week (weekday 1 Monday
        to 7 Sunday, hour 0-23 in the user's local time), averageFriends (different friends online
        in that hour, averaged over the period) and mostFriends. best lists the top hours. With
        `users`, only those friends count and timesAllOnline says how often all of them were
        online in that hour: "when are Alice and Bob usually both on". Pass utcOffsetMinutes, or
        the hours are UTC.
        """ + PresenceOnly)]
    public async Task<McpAggregate<BestTimeResult>> GetBestTimeToPlay(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Only these friends, comma separated usr_ ids or display names. Default every friend.")] string? users = null,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        var chosen = new List<McpResolvedUser>();
        foreach (var name in (users ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var one = await resolver.ResolveAsync(who.Id, name, "users", cancellationToken);
            if (one is not McpUserResolution.Found(var resolved)) return new McpAggregate<BestTimeResult>(who, null, NeedsDisambiguation: ((McpUserResolution.Unclear)one).Choices);
            chosen.Add(resolved);
        }
        var result = await activity.BestTimeAsync(who.Id, window, chosen.Select(c => c.UserId).ToList(), cancellationToken);
        return new McpAggregate<BestTimeResult>(who, result, ResolvedUsers: chosen.Count > 0 ? chosen : null);
    }

    [McpServerTool(Name = "get_friend_activity_pattern", Title = "A friend's activity pattern", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        When one friend is usually online: their time online by hour (0-23), by weekday (1 Monday
        to 7 Sunday) and by hour of the week, in the user's local time, with the number of
        sessions. Answers "when is X usually on". Pass utcOffsetMinutes, or the hours are UTC.
        """ + PresenceOnly)]
    public async Task<McpAggregate<FriendPatternResult>> GetFriendActivityPattern(
        [Description(McpArgs.User)] string user,
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        var target = await resolver.ResolveAsync(who.Id, user, "user", cancellationToken);
        if (target is not McpUserResolution.Found(var found)) return new McpAggregate<FriendPatternResult>(who, null, NeedsDisambiguation: ((McpUserResolution.Unclear)target).Choices);
        return new McpAggregate<FriendPatternResult>(who, await activity.FriendPatternAsync(who.Id, window, found.UserId, cancellationToken), found);
    }

    [McpServerTool(Name = "get_my_activity", Title = "My activity", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        The account's own activity in a period: playtime, sessions (stays less than ten minutes
        apart are one session), instances, worlds and active days; the worlds it spent the most
        time in; playtime by year, month, week, weekday (1 Monday to 7 Sunday) and hour (0-23) in
        the user's local time; and its streaks. Answers "how much did I play this month", "which
        worlds do I spend my time in", "when do I usually play".
        """ + GameLogOnly)]
    public async Task<McpAggregate<OwnActivityResult>> GetMyActivity(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Worlds to list, 1-200 (default 10).")] int topWorlds = 10,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        return new McpAggregate<OwnActivityResult>(who, await activity.OwnActivityAsync(who.Id, window, topWorlds, cancellationToken));
    }

    [McpServerTool(Name = "get_activity_timeline", Title = "Activity timeline", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        The account's playtime per day, week, month or year of the user's calendar, oldest first;
        buckets without playtime are left out. Keys look like 2026-10-05, 2026-W41, 2026-10 and
        2026. Answers "how did my playtime change over the year". By day, at most the last 1000
        days are listed.
        """ + GameLogOnly)]
    public async Task<McpAggregate<ActivityTimelineResult>> GetActivityTimeline(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("day (default), week, month or year.")] string? bucket = null,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        return await activity.TimelineAsync(who.Id, window, bucket, cancellationToken) switch
        {
            VrcxProblem problem => throw new McpException(problem.Detail ?? "`bucket` must be day, week, month or year."),
            ActivityTimelineResult timeline => new McpAggregate<ActivityTimelineResult>(who, timeline),
        };
    }

    [McpServerTool(Name = "get_activity_streaks", Title = "Activity streaks", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        The account's streaks: activeDays, the longest run of days in a row with playtime and
        when it was, the longest break between two active days, and the current streak (0 unless
        it reaches today or yesterday). Days are the user's local days.
        """ + GameLogOnly)]
    public async Task<McpAggregate<ActivityStreaksResult>> GetActivityStreaks(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default all.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes, "all");
        return new McpAggregate<ActivityStreaksResult>(who, await activity.StreaksAsync(who.Id, window, cancellationToken));
    }

    [McpServerTool(Name = "get_invite_history", Title = "Invite history", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Invites and invite requests per user in a period: how many invites and invite requests
        each user sent the account, and how many the account sent them where VRChat listed those.
        Most first. Answers "who invites me the most". Counted from the notifications the server
        stored; for the notifications themselves use get_notifications.
        """)]
    public async Task<McpAggregate<InviteCountsResult>> GetInviteHistory(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("People to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        return new McpAggregate<InviteCountsResult>(who, await activity.InviteCountsAsync(who.Id, window, limit, cancellationToken));
    }

    [McpServerTool(Name = "get_friend_changes", Title = "Friend changes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        How often each friend changed status, avatar, bio or name in a period, most changes first;
        one friend only with `user`. Answers "who changes avatar the most". These are counts: for
        the changes themselves use get_user_history or search_feed. Only changes the server
        observed while it was running are counted.
        """)]
    public async Task<McpAggregate<FriendChangesResult>> GetFriendChanges(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Only this friend. " + McpArgs.User)] string? user = null,
        [Description("Friends to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        McpResolvedUser? found = null;
        if (!string.IsNullOrWhiteSpace(user))
        {
            var target = await resolver.ResolveAsync(who.Id, user, "user", cancellationToken);
            if (target is not McpUserResolution.Found(var resolved)) return new McpAggregate<FriendChangesResult>(who, null, NeedsDisambiguation: ((McpUserResolution.Unclear)target).Choices);
            found = resolved;
        }
        return new McpAggregate<FriendChangesResult>(who, await activity.FriendChangesAsync(who.Id, window, found?.UserId, limit, cancellationToken), found);
    }

    [McpServerTool(Name = "recall_encounter", Title = "Recall an encounter", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Find people the account was in an instance with, friends or not, by any mix of: part of
        their name (a name they had before counts), a world (wrld_ id or part of its name), a
        period, and someone who was there at the same time. Newest meeting first, each with
        isFriend, encounters, firstSeen, lastSeen and the two worlds they were last seen in.
        Answers "who was that Mika I met in the Black Cat last week", "who was there when I was
        with Alice". Give at least one of name, world, withUser or a period.
        """ + GameLogOnly)]
    public async Task<McpAggregate<RecallResult>> RecallEncounter(
        [Description(McpArgs.Account)] string? account = null,
        [Description("Part of the person's display name, current or earlier.")] string? name = null,
        [Description("A wrld_ id, or part of the world's name.")] string? world = null,
        [Description("Someone who was in the instance at the same time. " + McpArgs.User)] string? withUser = null,
        [Description(McpArgs.TimeWindow + " Default all.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("People to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var given = McpArgs.GivenWindow(activity, timeWindow, from, to, utcOffsetMinutes);
        if (given is null && string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(world) && string.IsNullOrWhiteSpace(withUser))
            throw new McpException("Give at least one of `name`, `world`, `withUser` or a period (`timeWindow`, or `from`/`to`).");
        var window = given ?? McpArgs.Window(activity, null, null, null, utcOffsetMinutes, "all");
        McpResolvedUser? with = null;
        if (!string.IsNullOrWhiteSpace(withUser))
        {
            var target = await resolver.ResolveAsync(who.Id, withUser, "withUser", cancellationToken);
            if (target is not McpUserResolution.Found(var resolved)) return new McpAggregate<RecallResult>(who, null, NeedsDisambiguation: ((McpUserResolution.Unclear)target).Choices);
            with = resolved;
        }
        return new McpAggregate<RecallResult>(who, await activity.RecallAsync(who.Id, window, name, world, with?.UserId, limit, cancellationToken), with);
    }

    [McpServerTool(Name = "get_companions_of", Title = "A user's companions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Who a user is most often seen with, in the instances the account was in with them: for
        each companion, the time all three were there, sharedDays, instances and
        lastSeenTogether, most days first. Answers "who does X usually come with". It only knows
        the instances the account was in itself.
        """ + GameLogOnly)]
    public async Task<McpAggregate<CompanionsResult>> GetCompanionsOf(
        [Description(McpArgs.User)] string user,
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default all.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("People to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes, "all");
        var target = await resolver.ResolveAsync(who.Id, user, "user", cancellationToken);
        if (target is not McpUserResolution.Found(var found)) return new McpAggregate<CompanionsResult>(who, null, NeedsDisambiguation: ((McpUserResolution.Unclear)target).Choices);
        return new McpAggregate<CompanionsResult>(who, await activity.CompanionsAsync(who.Id, window, found.UserId, limit, cancellationToken), found);
    }

    [McpServerTool(Name = "get_friend_circles", Title = "Friend circles", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Groups of the account's friends who know each other, worked out from the stored
        mutual-friend links: each circle with its size, density (the share of its pairs who are
        friends with each other) and members, best connected first. Answers "what friend groups do
        I have". The links are whatever the last fetch from the web UI's Charts page stored; this
        never fetches, and the caveats say when the links are sparse or old. For one friend's
        mutual friends use get_mutual_friends.
        """)]
    public async Task<McpAggregate<FriendCirclesResult>> GetFriendCircles(
        [Description(McpArgs.Account)] string? account = null,
        [Description("Circles to return, 1-200 (default 20).")] int limit = ActivityQueries.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        return new McpAggregate<FriendCirclesResult>(who, await activity.FriendCirclesAsync(who.Id, limit, cancellationToken));
    }

    [McpServerTool(Name = "summarize_social_period", Title = "Summarize a period", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        A period in one answer, for a recap ("how was my month", "my year in VRChat"): the
        account's own activity (own), who it spent the most time with (mostTimeWith), the people
        who are not friends it met on the most days (nonFriendsOftenSeen), friends it saw less of
        (fadingFriends) and invites. Each part is what its own tool returns; use this instead of
        calling them one by one.
        """ + GameLogOnly)]
    public async Task<McpAggregate<PeriodSummaryResult>> SummarizeSocialPeriod(
        [Description(McpArgs.Account)] string? account = null,
        [Description(McpArgs.TimeWindow + " Default 30d.")] string? timeWindow = null,
        [Description(McpArgs.From)] DateTimeOffset? from = null,
        [Description(McpArgs.To)] DateTimeOffset? to = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Rows per list, 1-50 (default 10).")] int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        var window = McpArgs.Window(activity, timeWindow, from, to, utcOffsetMinutes);
        return new McpAggregate<PeriodSummaryResult>(who, await activity.PeriodSummaryAsync(who.Id, window, limit, cancellationToken));
    }
}
