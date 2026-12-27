using System.Globalization;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Activity;

// The account's own playtime and friends' time online, both cut into the caller's local hours,
// and the counts that need no interval arithmetic (invites, profile changes, circles).
public sealed partial class ActivityQueries
{
    // The account's own stays cut to the window, with their ends as instants and as the caller's wall-clock time.
    private const string StaysSql = """
        stays AS (
            SELECT o.instance_location, GREATEST(o.joined_at, {1}) AS starts_utc, LEAST(o.ends_at, {2}) AS ends_utc,
                   (GREATEST(o.joined_at, {1}) AT TIME ZONE 'UTC') + make_interval(mins => {4}) AS starts_at,
                   (LEAST(o.ends_at, {2}) AT TIME ZONE 'UTC') + make_interval(mins => {4}) AS ends_at
            FROM own o
            WHERE o.ends_at >= {1}
        ),
        -- Two simultaneous clients make two visits, but only one hour of play per hour.
        playing AS (
            SELECT lower(span) AS starts_at, upper(span) AS ends_at
            FROM (SELECT unnest(range_agg(tsrange(starts_at, ends_at))) AS span
                  FROM stays WHERE ends_at > starts_at) merged
        )
        """;

    private const string WithStays = "WITH " + GameLogScope.OwnStaysSql + ",\n" + StaysSql + "\n";

    // A span cut into the local hours it covers, with the seconds it spent in each. "FROM <source> s" goes between the two.
    private const string SlicesHead = """
        slices AS MATERIALIZED (
            SELECT h, EXTRACT(EPOCH FROM (LEAST(s.ends_at, h + interval '1 hour') - GREATEST(s.starts_at, h)))::float8 AS sec

        """;

    private const string SlicesTail = """

            CROSS JOIN LATERAL generate_series(date_trunc('hour', s.starts_at), s.ends_at - interval '1 microsecond', interval '1 hour') AS h
            WHERE s.ends_at > s.starts_at
        )
        """;

    private sealed class TotalsSqlRow
    {
        public double Seconds { get; set; }
        public int Visits { get; set; }
        public int Sessions { get; set; }
        public int Instances { get; set; }
        public int Worlds { get; set; }
        public int ActiveDays { get; set; }
        public int LongestStreak { get; set; }
        public DateOnly? LongestStreakStart { get; set; }
        public int LongestBreak { get; set; }
        public int LatestStreak { get; set; }
        public DateOnly? FirstActiveDay { get; set; }
        public DateOnly? LastActiveDay { get; set; }
    }

    // Stays less than ten minutes apart are one session: changing instance is not stopping to play.
    // Runs of days are found the usual way: a day minus its rank is the same for every day of a run.
    private const string TotalsSql = WithStays + """
        , runs AS (
            SELECT CASE WHEN s.starts_at <= max(s.ends_at) OVER (ORDER BY s.starts_at, s.ends_at ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) + interval '10 minutes'
                        THEN 0 ELSE 1 END AS begins
            FROM stays s
        ),
        days AS (
            SELECT DISTINCT d::date AS d
            FROM stays s
            CROSS JOIN LATERAL generate_series(date_trunc('day', s.starts_at), s.ends_at - interval '1 microsecond', interval '1 day') AS d
            WHERE s.ends_at > s.starts_at
        ),
        islands AS (
            SELECT d, d - (row_number() OVER (ORDER BY d))::int AS island, d - lag(d) OVER (ORDER BY d) - 1 AS gap
            FROM days
        ),
        streaks AS (
            SELECT min(d) AS first_day, max(d) AS last_day, count(*)::int AS length FROM islands GROUP BY island
        )
        SELECT (SELECT COALESCE(sum(EXTRACT(EPOCH FROM (ends_at - starts_at))), 0)::float8 FROM playing) AS "Seconds",
               (SELECT count(*)::int FROM stays) AS "Visits",
               (SELECT COALESCE(sum(begins), 0)::int FROM runs) AS "Sessions",
               (SELECT count(DISTINCT instance_location)::int FROM stays) AS "Instances",
               (SELECT count(DISTINCT i.world_id)::int FROM stays s JOIN instances i ON i.location = s.instance_location) AS "Worlds",
               (SELECT count(*)::int FROM days) AS "ActiveDays",
               (SELECT COALESCE(max(length), 0)::int FROM streaks) AS "LongestStreak",
               (SELECT first_day FROM streaks ORDER BY length DESC, first_day DESC LIMIT 1) AS "LongestStreakStart",
               (SELECT COALESCE(max(gap), 0)::int FROM islands) AS "LongestBreak",
               COALESCE((SELECT length FROM streaks ORDER BY last_day DESC LIMIT 1), 0)::int AS "LatestStreak",
               (SELECT min(d) FROM days) AS "FirstActiveDay",
               (SELECT max(d) FROM days) AS "LastActiveDay"
        """;

    private sealed class BucketSqlRow
    {
        public string Kind { get; set; } = "";
        public string Key { get; set; } = "";
        public double Seconds { get; set; }
    }

    // {5} the kinds of bucket wanted. Weeks are ISO 8601's (Monday first), as are the weekday numbers.
    private const string BucketsSql = WithStays + ", " + SlicesHead + "    FROM playing s" + SlicesTail + """

        SELECT 'year' AS "Kind", to_char(h, 'YYYY') AS "Key", sum(sec)::float8 AS "Seconds" FROM slices WHERE 'year' = ANY({5}) GROUP BY 2
        UNION ALL SELECT 'month', to_char(h, 'YYYY-MM'), sum(sec)::float8 FROM slices WHERE 'month' = ANY({5}) GROUP BY 2
        UNION ALL SELECT 'week', to_char(h, 'IYYY-"W"IW'), sum(sec)::float8 FROM slices WHERE 'week' = ANY({5}) GROUP BY 2
        UNION ALL SELECT 'day', to_char(h, 'YYYY-MM-DD'), sum(sec)::float8 FROM slices WHERE 'day' = ANY({5}) GROUP BY 2
        UNION ALL SELECT 'weekday', to_char(h, 'ID'), sum(sec)::float8 FROM slices WHERE 'weekday' = ANY({5}) GROUP BY 2
        UNION ALL SELECT 'hour', to_char(h, 'HH24'), sum(sec)::float8 FROM slices WHERE 'hour' = ANY({5}) GROUP BY 2
        ORDER BY 1, 2
        """;

    private sealed class WorldSqlRow
    {
        public string WorldId { get; set; } = "";
        public string WorldName { get; set; } = "";
        public string? ThumbnailImageUrl { get; set; }
        public double Seconds { get; set; }
        public int Visits { get; set; }
        public DateTimeOffset LastVisited { get; set; }
    }

    // {5} the row limit.
    private const string TopWorldsSql = WithStays + """
        SELECT i.world_id AS "WorldId", COALESCE(NULLIF(w.name, ''), i.world_id) AS "WorldName", w.thumbnail_image_url AS "ThumbnailImageUrl",
               COALESCE(sum(EXTRACT(EPOCH FROM (s.ends_utc - s.starts_utc))), 0)::float8 AS "Seconds", count(*)::int AS "Visits", max(s.ends_utc) AS "LastVisited"
        FROM stays s
        JOIN instances i ON i.location = s.instance_location
        JOIN worlds w ON w.id = i.world_id
        GROUP BY i.world_id, w.name, w.thumbnail_image_url
        ORDER BY "Seconds" DESC, "Visits" DESC, i.world_id
        LIMIT {5}
        """;

    private static readonly string[] OwnBuckets = ["year", "month", "week", "weekday", "hour"];

    /// <summary>
    /// The account's own activity from its game log: playtime, sessions, the worlds it spent the
    /// most time in, playtime by year, month, week, weekday and hour of the caller's clock, and
    /// its streaks of active days.
    /// </summary>
    public async Task<OwnActivityResult> OwnActivityAsync(string accountId, TimeWindow window, int topWorlds, CancellationToken ct) =>
        await OwnActivityAsync(accountId, window, topWorlds, await CoverageAsync(accountId, window, ct), ct);

    private async Task<OwnActivityResult> OwnActivityAsync(string accountId, TimeWindow window, int topWorlds, CoverageRow coverage, CancellationToken ct)
    {
        var totals = await TotalsAsync(accountId, window, ct);
        var buckets = await BucketRowsAsync(accountId, window, OwnBuckets, ct);
        var worlds = await WorldRowsAsync(accountId, window, Limit(topWorlds <= 0 ? 10 : topWorlds), ct);

        var streaks = Streaks(totals, window);
        List<ActivityBucket> Of(string kind) => buckets.Where(b => b.Kind == kind).Select(b => new ActivityBucket(Unpadded(kind, b.Key), Ms(b.Seconds))).ToList();
        var top = worlds.Select(w => new ActivityWorldRow(w.WorldId, w.WorldName, w.ThumbnailImageUrl, Ms(w.Seconds), w.Visits, w.LastVisited)).ToList();
        var summary = totals.Visits == 0
            ? $"The game log has no playtime for the account in {window.Label}."
            : $"In {window.Label} the account played {Human(Ms(totals.Seconds))} in {totals.Sessions} sessions on {totals.ActiveDays} days, across {totals.Worlds} worlds"
              + (top.Count > 0 ? $"; most of it in {top[0].WorldName} ({Human(top[0].TimeMs)})." : ".");
        return new OwnActivityResult(window,
            new ActivityTotals(Ms(totals.Seconds), totals.Sessions, totals.Visits, totals.Instances, totals.Worlds, totals.ActiveDays),
            streaks, top, Of("year"), Of("month"), Of("week"), Of("weekday"), Of("hour"), summary, OwnCaveats(coverage, window));
    }

    private static List<string> OwnCaveats(CoverageRow coverage, TimeWindow window)
    {
        var caveats = GameLogCaveats(coverage, window);
        caveats.Add("A stay without a logged end counts until the next stay or, for a running client, until now, up to 24 hours. Simultaneous visits count once toward total playtime.");
        return caveats;
    }

    // Hours and weekdays come zero-padded so they sort; callers get the plain number.
    private static string Unpadded(string kind, string key) =>
        kind is "hour" or "weekday" && int.TryParse(key, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : key;

    private ActivityStreaks Streaks(TotalsSqlRow totals, TimeWindow window)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromMinutes(window.UtcOffsetMinutes)).DateTime);
        var current = totals.LastActiveDay is { } last && last >= today.AddDays(-1) ? totals.LatestStreak : 0;
        return new ActivityStreaks(totals.ActiveDays, totals.LongestStreak, totals.LongestStreakStart,
            totals.LongestStreakStart?.AddDays(totals.LongestStreak - 1), totals.LongestBreak, current, totals.FirstActiveDay, totals.LastActiveDay);
    }

    /// <summary>The streaks alone: one statement instead of the three of <see cref="OwnActivityAsync(string, TimeWindow, int, CancellationToken)"/>.</summary>
    public async Task<ActivityStreaksResult> StreaksAsync(string accountId, TimeWindow window, CancellationToken ct)
    {
        var totals = await TotalsAsync(accountId, window, ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        var streaks = Streaks(totals, window);
        var summary = streaks.ActiveDays == 0
            ? $"The game log has no active day for the account in {window.Label}."
            : $"In {window.Label} the account was active on {streaks.ActiveDays} days; its longest streak is {streaks.LongestStreak} days from {streaks.LongestStreakStart:yyyy-MM-dd}, "
              + $"its longest break {streaks.LongestBreak} days, and its current streak {streaks.CurrentStreak} days.";
        return new ActivityStreaksResult(window, streaks, summary, OwnCaveats(coverage, window));
    }

    public static readonly string[] TimelineBuckets = ["day", "week", "month", "year"];

    private const int MaxTimelineDays = 1000;

    /// <summary>The account's playtime per day, week, month or year of the caller's calendar, oldest first. Buckets without playtime are left out.</summary>
    public async Task<Result<ActivityTimelineResult>> TimelineAsync(string accountId, TimeWindow window, string? bucket, CancellationToken ct)
    {
        var kind = string.IsNullOrWhiteSpace(bucket) ? "day" : bucket.Trim().ToLowerInvariant();
        if (!TimelineBuckets.Contains(kind)) return Errors.ActivityError.BadArgument("`bucket` must be day, week, month or year.");
        // A row per day of many years is more than a caller reads; the newest thousand days are kept.
        var truncated = kind == "day" && window.Length > TimeSpan.FromDays(MaxTimelineDays);
        var read = truncated ? window with { From = window.To.AddDays(-MaxTimelineDays) } : window;

        var buckets = await BucketRowsAsync(accountId, read, [kind], ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        var rows = buckets.Select(b => new ActivityBucket(b.Key, Ms(b.Seconds))).ToList();
        var caveats = OwnCaveats(coverage, window);
        if (truncated) caveats.Add($"Only the last {MaxTimelineDays} days are listed by day; ask for weeks or months to see further back.");
        var summary = rows.Count == 0
            ? $"The game log has no playtime for the account in {window.Label}."
            : $"In {window.Label} the account played {Human(rows.Sum(r => r.TimeMs))} over {rows.Count} {kind}s with playtime; the most in {rows.MaxBy(r => r.TimeMs)!.Key} ({Human(rows.Max(r => r.TimeMs))}).";
        return new ActivityTimelineResult(window, kind, rows, truncated, summary, caveats);
    }

    // A friend's time online: from an online event to the next event that says otherwise. Events
    // from two days before the window are read so a session already running at its start is
    // known; one with no end yet runs until now, a day at most. The users go between the two.
    private const string SessionsHead = """
        sessions AS (
            SELECT e.user_id,
                   (GREATEST(e.at, {1}) AT TIME ZONE 'UTC') + make_interval(mins => {4}) AS starts_at,
                   (LEAST(COALESCE(e.next_at, LEAST({3}, e.at + interval '24 hours')), {2}) AT TIME ZONE 'UTC') + make_interval(mins => {4}) AS ends_at
            FROM (
                SELECT p.user_id, p.at, p.kind, lead(p.at) OVER (PARTITION BY p.user_id ORDER BY p.at, p.id) AS next_at
                FROM presence_events p
                WHERE p.at >= {1} - interval '2 days' AND p.at < {2} AND p.kind IN ('online', 'offline', 'active')

        """;

    private const string SessionsTail = """

            ) e
            WHERE e.kind = 'online' AND COALESCE(e.next_at, {3}) > {1}
        )
        """;

    // {5} the chosen friends, or an empty list for every friend.
    private const string OfFriends = "          AND p.user_id IN (SELECT f.friend_user_id FROM friendships f WHERE f.owner_user_id = {0} AND f.ended_at IS NULL) AND (cardinality({5}) = 0 OR p.user_id = ANY({5}))";
    private const string OfUsers = "          AND p.user_id = ANY({5})";

    private sealed class HourOfWeekSqlRow
    {
        public int Weekday { get; set; }
        public int Hour { get; set; }
        public double AverageFriends { get; set; }
        public int MostFriends { get; set; }
        public int TimesAllOnline { get; set; }
        public int Occurrences { get; set; }
    }

    // {6} how many friends were chosen, to count the hours all of them were online. Every hour of
    // the window is a slot, so an hour nobody was online in pulls the average down as it should.
    private const string BestTimeSql = "WITH " + SessionsHead + OfFriends + SessionsTail + """
        , hours AS (
            SELECT s.user_id, h
            FROM sessions s
            CROSS JOIN LATERAL generate_series(date_trunc('hour', s.starts_at), s.ends_at - interval '1 microsecond', interval '1 hour') AS h
            WHERE s.ends_at > s.starts_at
        ),
        per AS (
            SELECT h, count(DISTINCT user_id)::int AS n FROM hours GROUP BY h
        ),
        slots AS (
            SELECT h FROM generate_series(
                date_trunc('hour', ({1} AT TIME ZONE 'UTC') + make_interval(mins => {4})),
                (({2} AT TIME ZONE 'UTC') + make_interval(mins => {4})) - interval '1 microsecond',
                interval '1 hour') AS h
        )
        SELECT EXTRACT(ISODOW FROM s.h)::int AS "Weekday", EXTRACT(HOUR FROM s.h)::int AS "Hour",
               avg(COALESCE(p.n, 0))::float8 AS "AverageFriends", max(COALESCE(p.n, 0))::int AS "MostFriends",
               (count(*) FILTER (WHERE p.n >= {6}))::int AS "TimesAllOnline", count(*)::int AS "Occurrences"
        FROM slots s
        LEFT JOIN per p ON p.h = s.h
        GROUP BY 1, 2
        ORDER BY 1, 2
        """;

    private const int MaxBestTimeDays = 366;

    /// <summary>
    /// When the account's friends are online: for each hour of the caller's week, how many
    /// different friends were online in it, averaged over the window. With
    /// <paramref name="userIds"/> only those friends count, and TimesAllOnline says how often all
    /// of them were online in that hour.
    /// </summary>
    public async Task<BestTimeResult> BestTimeAsync(string accountId, TimeWindow window, IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var coverage = await CoverageAsync(accountId, window, ct);
        var caveats = PresenceCaveats(coverage, window);
        // Hours before the first recorded presence, or more than a year back, would only thin the averages.
        var from = window.From;
        if (coverage.PresenceSince is { } since && since > from) from = since;
        if (window.To - from > TimeSpan.FromDays(MaxBestTimeDays))
        {
            from = window.To.AddDays(-MaxBestTimeDays);
            caveats.Add($"Averaged over the last {MaxBestTimeDays} days of the window.");
        }
        var read = from < window.To ? window with { From = from } : window;
        var chosen = userIds.Distinct().ToArray();

        var found = await BestTimeRowsAsync(accountId, read, chosen, ct);
        var byCell = found.ToDictionary(r => (r.Weekday, r.Hour));
        var rows = new List<HourOfWeekRow>(7 * 24);
        for (var weekday = 1; weekday <= 7; weekday++)
            for (var hour = 0; hour < 24; hour++)
                rows.Add(byCell.TryGetValue((weekday, hour), out var r)
                    ? new HourOfWeekRow(weekday, hour, Math.Round(r.AverageFriends, 2), r.MostFriends, r.TimesAllOnline, r.Occurrences)
                    : new HourOfWeekRow(weekday, hour, 0, 0, 0, 0));

        var best = (chosen.Length > 1
                ? rows.Where(r => r.TimesAllOnline > 0).OrderByDescending(r => r.TimesAllOnline).ThenByDescending(r => r.AverageFriends)
                : rows.Where(r => r.AverageFriends > 0).OrderByDescending(r => r.AverageFriends).ThenByDescending(r => r.MostFriends))
            .Take(5).ToList();
        var whom = chosen.Length == 0 ? "friends" : "of the chosen friends";
        var summary = best.Count == 0
            ? chosen.Length > 1 ? $"The chosen friends were never all online in the same hour in {window.Label}." : $"No friend was seen online in {window.Label}."
            : chosen.Length > 1
                ? $"In {window.Label} all {chosen.Length} chosen friends were online together most often on {Day(best[0].Weekday)} at {best[0].Hour:00}:00 ({best[0].TimesAllOnline} times)."
                : $"In {window.Label} the most {whom} are online on {Day(best[0].Weekday)} at {best[0].Hour:00}:00, {best[0].AverageFriends.ToString("0.#", CultureInfo.InvariantCulture)} on average.";
        return new BestTimeResult(window, chosen, rows, best, summary, caveats);
    }

    private static string Day(int isoWeekday) => isoWeekday switch
    {
        1 => "Monday", 2 => "Tuesday", 3 => "Wednesday", 4 => "Thursday", 5 => "Friday", 6 => "Saturday", _ => "Sunday",
    };

    private const string PatternSql = "WITH " + SessionsHead + OfUsers + SessionsTail + ", " + SlicesHead + "    FROM sessions s" + SlicesTail + """

        SELECT 'hour' AS "Kind", to_char(h, 'HH24') AS "Key", sum(sec)::float8 AS "Seconds" FROM slices GROUP BY 2
        UNION ALL SELECT 'weekday', to_char(h, 'ID'), sum(sec)::float8 FROM slices GROUP BY 2
        UNION ALL SELECT 'cell', to_char(h, 'ID HH24'), sum(sec)::float8 FROM slices GROUP BY 2
        UNION ALL SELECT 'sessions', '', count(*)::float8 FROM sessions WHERE ends_at > starts_at
        ORDER BY 1, 2
        """;

    /// <summary>One friend's time online by hour, by weekday and by hour of the week of the caller's clock.</summary>
    public async Task<FriendPatternResult> FriendPatternAsync(string accountId, TimeWindow window, string userId, CancellationToken ct)
    {
        var buckets = await PatternRowsAsync(accountId, window, userId, ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct) ?? userId;

        List<ActivityBucket> Of(string kind) => buckets.Where(b => b.Kind == kind).Select(b => new ActivityBucket(Unpadded(kind, b.Key), Ms(b.Seconds))).ToList();
        var byHour = Of("hour");
        var byWeekday = Of("weekday");
        var cells = buckets.Where(b => b.Kind == "cell")
            .Select(b => new HourOfWeekTime(int.Parse(b.Key.AsSpan(0, 1), CultureInfo.InvariantCulture), int.Parse(b.Key.AsSpan(2), CultureInfo.InvariantCulture), Ms(b.Seconds)))
            .ToList();
        var sessions = (int)(buckets.FirstOrDefault(b => b.Kind == "sessions")?.Seconds ?? 0);
        var online = byHour.Sum(b => b.TimeMs);

        var caveats = PresenceCaveats(coverage, window);
        if (userId == accountId) caveats.Add("Presence is recorded for friends, not for the account itself; its own playtime is in the game log.");
        var summary = online == 0
            ? $"{name} was not seen online in {window.Label}."
            : $"In {window.Label} {name} was online {Human(online)} in {sessions} sessions, most on {Day(int.Parse(byWeekday.MaxBy(b => b.TimeMs)!.Key, CultureInfo.InvariantCulture))}s "
              + $"and around {int.Parse(byHour.MaxBy(b => b.TimeMs)!.Key, CultureInfo.InvariantCulture):00}:00.";
        return new FriendPatternResult(window, userId, name, online, sessions, byHour, byWeekday, cells, summary, caveats);
    }

    private static readonly string[] InviteTypes = ["invite", "requestInvite"];

    /// <summary>
    /// Invites and invite requests per user in the window, counted from the stored notifications:
    /// what each user sent the account, and what the account sent them where VRChat listed it.
    /// With <paramref name="user"/> only the person with that usr_ id, or those whose name contains the text.
    /// </summary>
    public async Task<InviteCountsResult> InviteCountsAsync(string accountId, TimeWindow window, int limit, CancellationToken ct, string? user = null)
    {
        var id = IsUserId(user) ? user : null;
        var like = id is null && !string.IsNullOrEmpty(user) ? LikePattern.Containing(user) : null;
        var (from, to) = (window.From, window.To);
        var perUser = db.Notifications.AsNoTracking()
            .Where(n => n.OwnerUserId == accountId && n.CreatedAt >= from && n.CreatedAt < to && InviteTypes.Contains(n.Type))
            .Select(n => new { Other = n.SenderUserId == accountId ? n.ReceiverUserId : n.SenderUserId, Sent = n.SenderUserId == accountId, n.Type, n.CreatedAt })
            .Where(n => n.Other != null && n.Other != accountId)
            .GroupBy(n => n.Other!)
            .Select(g => new
            {
                UserId = g.Key,
                InvitesReceived = g.Count(n => !n.Sent && n.Type == "invite"),
                InviteRequestsReceived = g.Count(n => !n.Sent && n.Type == "requestInvite"),
                InvitesSent = g.Count(n => n.Sent && n.Type == "invite"),
                InviteRequestsSent = g.Count(n => n.Sent && n.Type == "requestInvite"),
                Total = g.Count(),
                LastAt = g.Max(n => n.CreatedAt),
            });
        var found = await (
            from r in perUser
            join u in db.Users on r.UserId equals u.Id into users
            from u in users.DefaultIfEmpty()
            where (id == null || r.UserId == id) && (like == null || EF.Functions.ILike(u!.DisplayName, like, LikePattern.Escape))
            orderby r.Total descending, r.LastAt descending, r.UserId
            select new
            {
                r.UserId, DisplayName = u != null ? u.DisplayName : null,
                IsFriend = db.Friendships.Any(f => f.OwnerUserId == accountId && f.FriendUserId == r.UserId && f.EndedAt == null),
                r.InvitesReceived, r.InviteRequestsReceived, r.InvitesSent, r.InviteRequestsSent, r.Total, r.LastAt,
            }).Take(Limit(limit)).ToListAsync(ct);

        var rows = found.Select(r => new InviteCountRow(r.UserId, string.IsNullOrEmpty(r.DisplayName) ? r.UserId : r.DisplayName, r.IsFriend,
            r.InvitesReceived, r.InviteRequestsReceived, r.InvitesSent, r.InviteRequestsSent, r.Total, r.LastAt)).ToList();
        var summary = rows.Count == 0
            ? $"No invite or invite request is stored for {window.Label}."
            : $"In {window.Label} {rows[0].DisplayName} leads with {rows[0].InvitesReceived} invites and {rows[0].InviteRequestsReceived} invite requests to the account; {rows.Count} people are listed.";
        return new InviteCountsResult(window, rows.Count, rows, summary,
        [
            "Counted from the notifications the server stored; one that came and went while the server was not logged in is missing.",
            "Invites the account sent are only counted where VRChat listed them among its notifications, which it rarely does.",
        ]);
    }

    /// <summary>
    /// How often each friend changed status, avatar, bio or name in the window, most changes
    /// first; one friend only with <paramref name="userId"/>.
    /// </summary>
    public async Task<FriendChangesResult> FriendChangesAsync(string accountId, TimeWindow window, string? userId, int limit, CancellationToken ct)
    {
        var (from, to) = (window.From, window.To);
        var friends = db.Friendships.AsNoTracking().CurrentOf(accountId);
        if (!string.IsNullOrWhiteSpace(userId)) friends = friends.Where(f => f.FriendUserId == userId);
        var found = await friends
            .Select(f => new
            {
                UserId = f.FriendUserId,
                f.Friend.DisplayName,
                Status = db.UserStatusChanges.Count(c => c.UserId == f.FriendUserId && c.ChangedAt >= from && c.ChangedAt < to),
                Avatar = db.UserAvatarChanges.Count(c => c.UserId == f.FriendUserId && c.ChangedAt >= from && c.ChangedAt < to),
                Bio = db.UserBioChanges.Count(c => c.UserId == f.FriendUserId && c.ChangedAt >= from && c.ChangedAt < to),
                Name = db.UserDisplayNameChanges.Count(c => c.UserId == f.FriendUserId && c.ChangedAt >= from && c.ChangedAt < to),
            })
            .Where(r => r.Status + r.Avatar + r.Bio + r.Name > 0)
            .OrderByDescending(r => r.Status + r.Avatar + r.Bio + r.Name).ThenBy(r => r.UserId)
            .Take(Limit(limit))
            .ToListAsync(ct);

        var rows = found.Select(r => new FriendChangeRow(r.UserId, r.DisplayName, r.Status, r.Avatar, r.Bio, r.Name, r.Status + r.Avatar + r.Bio + r.Name)).ToList();
        var summary = rows.Count == 0
            ? $"No friend's status, avatar, bio or name was seen changing in {window.Label}."
            : $"In {window.Label} {rows[0].DisplayName} changed the most: {rows[0].StatusChanges} status, {rows[0].AvatarChanges} avatar, {rows[0].BioChanges} bio and {rows[0].NameChanges} name changes; {rows.Count} friends are listed.";
        return new FriendChangesResult(window, rows, summary,
        [
            "Only changes the server observed while it was running and logged in are counted; the first value it saw of something is not a change.",
            "Avatar changes are only seen while VRChat reports the friend's avatar, which it does not for friends who are offline.",
        ]);
    }

    private const int CircleMemberCap = 30;

    /// <summary>
    /// Groups of friends who know each other, from the mutual-friend links the server has stored.
    /// The links are whatever the last fetch from the Charts page left; this never refreshes them.
    /// The grouping is label propagation over the links between current friends: every friend
    /// takes the circle most of the friends they know are in, until nobody changes.
    /// </summary>
    public async Task<FriendCirclesResult> FriendCirclesAsync(string accountId, int limit, CancellationToken ct)
    {
        var friendIds = db.Friendships.CurrentOf(accountId).Select(f => f.FriendUserId);
        var friends = await db.Friendships.AsNoTracking().CurrentOf(accountId).Select(f => new { f.FriendUserId, f.Friend.DisplayName }).ToListAsync(ct);
        var links = await db.MutualFriendLinks.AsNoTracking()
            .Where(l => l.OwnerUserId == accountId && friendIds.Contains(l.FriendUserId) && friendIds.Contains(l.MutualUserId))
            .Select(l => new { l.FriendUserId, l.MutualUserId })
            .ToListAsync(ct);
        var meta = await db.MutualGraphMetas.AsNoTracking()
            .Where(m => m.OwnerUserId == accountId && friendIds.Contains(m.FriendUserId))
            .GroupBy(m => m.OwnerUserId)
            .Select(g => new { Fetched = g.Count(), OptedOut = g.Count(m => m.OptedOut), Oldest = g.Min(m => m.LastFetchedAt), Newest = g.Max(m => m.LastFetchedAt) })
            .FirstOrDefaultAsync(ct);

        var names = friends.GroupBy(f => f.FriendUserId).ToDictionary(g => g.Key, g => g.First().DisplayName);
        var edges = links.Where(l => l.FriendUserId != l.MutualUserId).Select(l => (l.FriendUserId, l.MutualUserId));
        var groups = FriendCircles.Group(names.Keys, edges);

        var circles = groups.Take(Limit(limit)).Select(g => new FriendCircle(g.Members.Count, g.Density,
            g.Members.Take(CircleMemberCap).Select(m => new CircleMember(m.UserId, names[m.UserId], m.LinksInside)).ToList(),
            g.Members.Count > CircleMemberCap)).ToList();
        var inCircles = groups.Sum(g => g.Members.Count);
        var fetched = meta?.Fetched ?? 0;

        var caveats = new List<string> { "Built from the mutual-friend links stored at the last fetch (started from the Charts page); this never asks VRChat, so friendships made since are missing." };
        if (fetched == 0) caveats.Add("No friend's mutual friends have been fetched yet, so there is nothing to group.");
        else if (fetched < names.Count) caveats.Add($"Mutual friends were fetched for {fetched} of {names.Count} friends; the links are sparse and the circles incomplete.");
        if (meta is { OptedOut: > 0 }) caveats.Add($"{meta.OptedOut} friends hide their connections; they only appear through the friends who list them.");
        if (meta is not null && fetched > 0) caveats.Add($"The stored links were fetched between {meta.Oldest:yyyy-MM-dd} and {meta.Newest:yyyy-MM-dd}.");
        var summary = circles.Count == 0
            ? $"No circle can be told from the stored links among {names.Count} friends."
            : $"{groups.Count} circles among {names.Count} friends; the largest has {circles[0].Size} members around {circles[0].Members[0].DisplayName}.";
        return new FriendCirclesResult(names.Count, fetched, meta?.OptedOut ?? 0, names.Count - inCircles, fetched > 0 ? meta!.Oldest : null, fetched > 0 ? meta!.Newest : null,
            circles, summary, caveats);
    }

    private async Task<TotalsSqlRow> TotalsAsync(string accountId, TimeWindow window, CancellationToken ct)
    {
        if (!db.Database.IsSqlite())
            return (await db.Database.SqlQueryRaw<TotalsSqlRow>(TotalsSql, WindowParameters(accountId, window)).ToListAsync(ct)).Single();

        var stays = await LocalStaysAsync(accountId, window, ct);
        var (merged, sessions) = MergeStays(stays);
        return LocalTotals(stays, merged, OffsetTicks(window), sessions);
    }

    private async Task<List<BucketSqlRow>> BucketRowsAsync(string accountId, TimeWindow window, string[] kinds, CancellationToken ct)
    {
        if (!db.Database.IsSqlite())
            return await db.Database.SqlQueryRaw<BucketSqlRow>(BucketsSql, [.. WindowParameters(accountId, window), kinds]).ToListAsync(ct);

        var stays = await LocalStaysAsync(accountId, window, ct);
        return LocalBuckets(MergeStays(stays).Merged, OffsetTicks(window), kinds);
    }

    private async Task<List<WorldSqlRow>> WorldRowsAsync(string accountId, TimeWindow window, int limit, CancellationToken ct) =>
        db.Database.IsSqlite()
            ? LocalWorlds(await LocalStaysAsync(accountId, window, ct), limit)
            : await db.Database.SqlQueryRaw<WorldSqlRow>(TopWorldsSql, [.. WindowParameters(accountId, window), limit]).ToListAsync(ct);

    private async Task<List<HourOfWeekSqlRow>> BestTimeRowsAsync(string accountId, TimeWindow window, string[] chosen, CancellationToken ct)
    {
        var count = chosen.Length == 0 ? int.MaxValue : chosen.Length;
        if (!db.Database.IsSqlite())
            return await db.Database.SqlQueryRaw<HourOfWeekSqlRow>(BestTimeSql, [.. WindowParameters(accountId, window), chosen, count]).ToListAsync(ct);

        var sessions = await LocalSessionsAsync(accountId, window, chosen, friendsOnly: true, ct);
        return LocalHeatmap(sessions, window, OffsetTicks(window), count);
    }

    private async Task<List<BucketSqlRow>> PatternRowsAsync(string accountId, TimeWindow window, string userId, CancellationToken ct)
    {
        string[] users = [userId];
        if (!db.Database.IsSqlite())
            return await db.Database.SqlQueryRaw<BucketSqlRow>(PatternSql, [.. WindowParameters(accountId, window), users]).ToListAsync(ct);

        var sessions = await LocalSessionsAsync(accountId, window, users, friendsOnly: false, ct);
        var pattern = LocalBuckets(sessions, OffsetTicks(window), ["hour", "weekday", "cell"]);
        pattern.Add(new BucketSqlRow { Kind = "sessions", Seconds = sessions.Count(s => s.End > s.Start) });
        return pattern;
    }
}
