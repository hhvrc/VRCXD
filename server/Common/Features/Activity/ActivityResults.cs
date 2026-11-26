namespace VRCX.Common.Features.Activity;

// What the social aggregates answer with. Every result carries the window it covers, a sentence
// that states the answer (summary) and what the stored data cannot know about it (caveats), so a
// caller that reads nothing else still gets the answer and its limits.

/// <summary>Whose time together to rank: the account's current friends, everyone else, or both.</summary>
public enum Audience
{
    Everyone = 0,
    Friends = 1,
    NonFriends = 2,
}

/// <summary>Someone the account shared instances with: the time both were there, on how many of the caller's days, and when last.</summary>
public sealed record CoPresenceRow(string UserId, string DisplayName, bool IsFriend, long TimeMs, int SharedDays, int Encounters, DateTimeOffset LastSeenTogether);

public sealed record CoPresenceResult(
    TimeWindow Window, string Audience, string OrderedBy, string? WorldId, int Total, IReadOnlyList<CoPresenceRow> Rows, string Summary, IReadOnlyList<string> Caveats);

/// <summary>A friend the account saw less of: the time together in the window and in the window before it.</summary>
public sealed record FadingFriendRow(string UserId, string DisplayName, long TimeMs, long PreviousTimeMs, long DropMs, DateTimeOffset LastSeenTogether);

public sealed record FadingFriendsResult(
    TimeWindow Window, TimeWindow PreviousWindow, long MinimumPreviousMs, int Total, IReadOnlyList<FadingFriendRow> Rows, string Summary, IReadOnlyList<string> Caveats);

/// <summary>
/// One hour of the caller's week. Weekday is ISO 8601's, 1 for Monday to 7 for Sunday; Hour is 0 to
/// 23. AverageFriends is how many different friends were online in that hour, averaged over the
/// times the hour came round in the window; MostFriends is the most in any one of them.
/// </summary>
public sealed record HourOfWeekRow(int Weekday, int Hour, double AverageFriends, int MostFriends, int TimesAllOnline, int Occurrences);

public sealed record BestTimeResult(
    TimeWindow Window, IReadOnlyList<string> UserIds, IReadOnlyList<HourOfWeekRow> Rows, IReadOnlyList<HourOfWeekRow> Best, string Summary, IReadOnlyList<string> Caveats);

/// <summary>Time in one bucket. Key is the hour (0 to 23), the ISO weekday (1 Monday to 7 Sunday), or a calendar key such as 2026, 2026-10, 2026-W43 or 2026-10-05.</summary>
public sealed record ActivityBucket(string Key, long TimeMs);

/// <summary>Time in one hour of the week, for a heat grid.</summary>
public sealed record HourOfWeekTime(int Weekday, int Hour, long TimeMs);

public sealed record FriendPatternResult(
    TimeWindow Window, string UserId, string DisplayName, long OnlineMs, int Sessions,
    IReadOnlyList<ActivityBucket> ByHour, IReadOnlyList<ActivityBucket> ByWeekday, IReadOnlyList<HourOfWeekTime> ByHourOfWeek,
    string Summary, IReadOnlyList<string> Caveats);

public sealed record ActivityTotals(long PlaytimeMs, int Sessions, int Visits, int Instances, int Worlds, int ActiveDays);

/// <summary>
/// Runs of days of the caller's calendar with any playtime. CurrentStreak is the run that reaches
/// today or yesterday, 0 when the newest run ended before that. LongestBreak is the most days in a
/// row without playtime between two active days of the window.
/// </summary>
public sealed record ActivityStreaks(
    int ActiveDays, int LongestStreak, DateOnly? LongestStreakStart, DateOnly? LongestStreakEnd, int LongestBreak, int CurrentStreak, DateOnly? FirstActiveDay, DateOnly? LastActiveDay);

public sealed record ActivityWorldRow(string WorldId, string WorldName, string? ThumbnailImageUrl, long TimeMs, int Visits, DateTimeOffset LastVisited);

public sealed record OwnActivityResult(
    TimeWindow Window, ActivityTotals Totals, ActivityStreaks Streaks, IReadOnlyList<ActivityWorldRow> TopWorlds,
    IReadOnlyList<ActivityBucket> ByYear, IReadOnlyList<ActivityBucket> ByMonth, IReadOnlyList<ActivityBucket> ByWeek,
    IReadOnlyList<ActivityBucket> ByWeekday, IReadOnlyList<ActivityBucket> ByHour,
    string Summary, IReadOnlyList<string> Caveats);

public sealed record ActivityTimelineResult(TimeWindow Window, string Bucket, IReadOnlyList<ActivityBucket> Rows, bool Truncated, string Summary, IReadOnlyList<string> Caveats);

public sealed record ActivityStreaksResult(TimeWindow Window, ActivityStreaks Streaks, string Summary, IReadOnlyList<string> Caveats);

public sealed record InviteCountRow(
    string UserId, string DisplayName, bool IsFriend, int InvitesReceived, int InviteRequestsReceived, int InvitesSent, int InviteRequestsSent, int Total, DateTimeOffset LastAt);

public sealed record InviteCountsResult(TimeWindow Window, int Total, IReadOnlyList<InviteCountRow> Rows, string Summary, IReadOnlyList<string> Caveats);

public sealed record FriendChangeRow(string UserId, string DisplayName, int StatusChanges, int AvatarChanges, int BioChanges, int NameChanges, int Total);

public sealed record FriendChangesResult(TimeWindow Window, IReadOnlyList<FriendChangeRow> Rows, string Summary, IReadOnlyList<string> Caveats);

public sealed record RecallWorld(string WorldId, string WorldName, DateTimeOffset LastSeenThere);

/// <summary>Someone the account was in an instance with, with the worlds it last saw them in (two at most).</summary>
public sealed record RecallRow(
    string UserId, string DisplayName, bool IsFriend, int Encounters, long TimeMs, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, IReadOnlyList<RecallWorld> Worlds);

public sealed record RecallResult(TimeWindow Window, int Total, IReadOnlyList<RecallRow> Rows, string Summary, IReadOnlyList<string> Caveats);

/// <summary>Someone seen with a given user: the time all three (they, the user and the account) were in one instance.</summary>
public sealed record CompanionRow(string UserId, string DisplayName, bool IsFriend, long TimeMs, int SharedDays, int Instances, DateTimeOffset LastSeenTogether);

public sealed record CompanionsResult(TimeWindow Window, string UserId, string DisplayName, int Total, IReadOnlyList<CompanionRow> Rows, string Summary, IReadOnlyList<string> Caveats);

public sealed record CircleMember(string UserId, string DisplayName, int LinksInside);

/// <summary>Friends who mostly know each other. Density is the share of the pairs inside it that are friends with each other, 0 to 1.</summary>
public sealed record FriendCircle(int Size, double Density, IReadOnlyList<CircleMember> Members, bool MembersTruncated);

public sealed record FriendCirclesResult(
    int Friends, int FriendsFetched, int FriendsOptedOut, int Unconnected, DateTimeOffset? OldestFetch, DateTimeOffset? NewestFetch,
    IReadOnlyList<FriendCircle> Circles, string Summary, IReadOnlyList<string> Caveats);

/// <summary>A period in one answer, for a recap: the account's own activity, who it spent the time with, who it saw less of, and invites.</summary>
public sealed record PeriodSummaryResult(
    TimeWindow Window, OwnActivityResult Own, CoPresenceResult MostTimeWith, CoPresenceResult NonFriendsOftenSeen, FadingFriendsResult FadingFriends, InviteCountsResult Invites,
    string Summary, IReadOnlyList<string> Caveats);

/// <summary>How often and when the account's game log last saw a user, for telling people with similar names apart.</summary>
public sealed record EncounterCount(string UserId, int Encounters, DateTimeOffset? LastSeen);
