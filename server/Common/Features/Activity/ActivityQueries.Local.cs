using System.Globalization;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Activity;

public sealed partial class ActivityQueries
{
    // SQLite stores UTC ticks. As in GameLogScope, bound a missing leave by the next
    // join or a day, keeping simultaneous clients that still have an open log.
    private const string LocalStays = """
        WITH own AS (
            SELECT s.instance_location, s.joined_at,
                   CASE WHEN s.left_at IS NOT NULL THEN s.left_at
                        WHEN s.open AND EXISTS (
                            SELECT 1 FROM game_log_clients c, json_each(c.open_logs) log
                            WHERE log.value ->> '$.accountId' = {0} AND log.value ->> '$.location' = s.instance_location
                        ) THEN min({3}, s.joined_at + 864000000000)
                        ELSE min(coalesce(s.next_at, CASE WHEN s.open THEN {3} ELSE s.joined_at END), s.joined_at + 864000000000)
                   END AS ends_at
            FROM (
                SELECT v.instance_location, v.joined_at,
                       min(v.left_at) FILTER (WHERE v.left_at > v.joined_at) AS left_at,
                       max(v.left_at IS NULL) AS open,
                       lead(v.joined_at) OVER (ORDER BY v.joined_at) AS next_at
                FROM stored_instance_visits v
                WHERE v.user_id = {0} AND v.source = 1 AND v.joined_at < {2}
                GROUP BY v.instance_location, v.joined_at
            ) s
        )

        """;

    private const string LocalTogether = LocalStays + """
        , together AS (
            SELECT o.user_id, m.instance_location,
                   max(o.joined_at, m.joined_at, {1}) AS starts_at,
                   min(coalesce(min(o.left_at), m.ends_at), m.ends_at, {2}) AS ends_at
            FROM own m
            JOIN stored_instance_visits o ON o.instance_location = m.instance_location AND o.source = 1 AND o.user_id <> {0}
                AND o.joined_at <= m.ends_at
                AND ((o.left_at IS NULL AND o.joined_at >= m.joined_at - 50000000) OR o.left_at >= m.joined_at)
            WHERE m.ends_at >= {1}
            GROUP BY o.user_id, m.instance_location, o.joined_at, m.joined_at, m.ends_at
            -- Written out as in GameLogScope: SQLite reads a bare ends_at here as m.ends_at, not the clipped alias.
            HAVING min(coalesce(min(o.left_at), m.ends_at), m.ends_at, {2}) >= max(o.joined_at, m.joined_at, {1})
        )

        """;

    private sealed class SpanRow
    {
        public string Id { get; set; } = "";
        public long Start { get; set; }
        public long End { get; set; }
        public string? World { get; set; }
        public string? Name { get; set; }
        public string? Thumbnail { get; set; }
    }

    private const string LocalOwn = LocalStays + """
        SELECT o.instance_location AS Id, max(o.joined_at, {1}) AS Start, min(o.ends_at, {2}) AS End,
               i.world_id AS World, w.name AS Name, w.thumbnail_image_url AS Thumbnail
        FROM own o JOIN instances i ON i.location = o.instance_location JOIN worlds w ON w.id = i.world_id
        WHERE o.ends_at >= {1} ORDER BY Start, End
        """;

    private const string LocalSessions = """
        WITH events AS (
            SELECT p.user_id, p.at, p.kind, lead(p.at) OVER (PARTITION BY p.user_id ORDER BY p.at, p.id) AS next_at
            FROM presence_events p
            WHERE p.at >= {1} - 1728000000000 AND p.at < {2} AND p.kind IN (0,1,2)
              AND ({6} = 0 OR p.user_id IN (SELECT friend_user_id FROM friendships WHERE owner_user_id = {0} AND ended_at IS NULL))
              AND (json_array_length({5}) = 0 OR p.user_id IN (SELECT value FROM json_each({5})))
        )
        SELECT user_id AS Id, max(at, {1}) AS Start, min(coalesce(next_at, min({3}, at + 864000000000)), {2}) AS End,
               NULL AS World, NULL AS Name, NULL AS Thumbnail
        FROM events WHERE kind = 0 AND coalesce(next_at, {3}) > {1}
        """;

    private async Task<List<T>> LocalRowsAsync<T>(string sql, string accountId, TimeWindow window, CancellationToken ct, object[] more)
    {
        var offset = TimeSpan.FromMinutes(window.UtcOffsetMinutes).Ticks;
        object[] args = [accountId, window.From.UtcTicks, window.To.UtcTicks, Now.UtcTicks, offset, .. more];
        for (var i = 5; i < args.Length; i++)
        {
            if (args[i] is DateTimeOffset at) args[i] = at.UtcTicks;
            if (args[i] is string[] ids) args[i] = System.Text.Json.JsonSerializer.Serialize(ids);
        }
        if (sql == CoverageSql)
        {
            var coverage = new CoverageRow
            {
                GameLogSince = await db.InstanceVisits.Where(v => v.UserId == accountId && v.Source == VisitSource.GameLog)
                    .MinAsync(v => (DateTimeOffset?)v.JoinedAt, ct),
                PresenceSince = await db.PresenceEvents.MinAsync(p => (DateTimeOffset?)p.At, ct),
            };
            return [(T)(object)coverage];
        }
        if (sql == BestTimeSql || sql == PatternSql)
        {
            var sessions = await db.Database.SqlQueryRaw<SpanRow>(LocalSessions, args[0], args[1], args[2], args[3], offset, args[5], sql == BestTimeSql ? 1 : 0).ToListAsync(ct);
            if (sql == BestTimeSql) return LocalHeatmap(sessions, window, offset, (int)more[1]).Cast<T>().ToList();
            var pattern = LocalBuckets(sessions, offset, ["hour", "weekday", "cell"]);
            pattern.Add(new BucketSqlRow { Kind = "sessions", Seconds = sessions.Count(s => s.End > s.Start) });
            return pattern.Cast<T>().ToList();
        }
        if (sql == TotalsSql || sql == TopWorldsSql || sql == BucketsSql)
        {
            var stays = await db.Database.SqlQueryRaw<SpanRow>(LocalOwn, args[..4]).ToListAsync(ct);
            if (sql == TopWorldsSql)
                return stays.GroupBy(s => s.World!).Select(g => new WorldSqlRow
                {
                    WorldId = g.Key, WorldName = string.IsNullOrEmpty(g.First().Name) ? g.Key : g.First().Name!,
                    ThumbnailImageUrl = g.First().Thumbnail, Visits = g.Count(),
                    LastVisited = new DateTimeOffset(g.Max(s => s.End), TimeSpan.Zero),
                    Seconds = g.Sum(s => (s.End - s.Start) / (double)TimeSpan.TicksPerSecond),
                }).OrderByDescending(w => w.Seconds).ThenByDescending(w => w.Visits).ThenBy(w => w.WorldId, StringComparer.Ordinal)
                    .Take((int)more[0]).Cast<T>().ToList();
            var merged = new List<SpanRow>();
            var sessions = 0;
            foreach (var stay in stays)
            {
                if (merged.Count == 0 || stay.Start - merged[^1].End > TimeSpan.TicksPerMinute * 10) sessions++;
                if (merged.Count == 0 || stay.Start > merged[^1].End) merged.Add(stay);
                else merged[^1].End = Math.Max(stay.End, merged[^1].End);
            }
            if (sql == BucketsSql) return LocalBuckets(merged, offset, (string[])more[0]).Cast<T>().ToList();
            return [(T)(object)LocalTotals(stays, merged, offset, sessions)];
        }
        var query = sql switch
        {
            CoPresenceSql + ByTime => LocalCoPresence + ByTime,
            CoPresenceSql + ByDays => LocalCoPresence + ByDays,
            FadingSql => LocalFading,
            CompanionsSql => LocalCompanions,
            RecallSql => LocalRecall,
            EncountersSql => LocalEncounters,
            _ => throw new InvalidOperationException("Unknown activity query."),
        };
        return await db.Database.SqlQueryRaw<T>(query, args).ToListAsync(ct);
    }

    private static TotalsSqlRow LocalTotals(List<SpanRow> stays, List<SpanRow> merged, long offset, int sessions)
    {
        var days = new SortedSet<DateOnly>();
        foreach (var s in merged)
            for (var day = (s.Start + offset) / TimeSpan.TicksPerDay; s.End > s.Start && day <= (s.End + offset - 1) / TimeSpan.TicksPerDay; day++)
                days.Add(DateOnly.FromDayNumber((int)day));
        var totals = new TotalsSqlRow
        {
            Seconds = merged.Sum(s => (s.End - s.Start) / (double)TimeSpan.TicksPerSecond),
            Visits = stays.Count, Sessions = sessions, ActiveDays = days.Count,
            Instances = stays.Select(s => s.Id).Distinct().Count(), Worlds = stays.Select(s => s.World).Distinct().Count(),
        };
        foreach (var day in days)
        {
            var gap = day.DayNumber - (totals.LastActiveDay ?? day).DayNumber - 1;
            totals.LongestBreak = Math.Max(totals.LongestBreak, gap);
            totals.LatestStreak = gap == 0 ? totals.LatestStreak + 1 : 1;
            if (totals.LatestStreak >= totals.LongestStreak)
            {
                totals.LongestStreak = totals.LatestStreak;
                totals.LongestStreakStart = day.AddDays(1 - totals.LatestStreak);
            }
            totals.FirstActiveDay ??= day;
            totals.LastActiveDay = day;
        }
        return totals;
    }

    private static IEnumerable<(long Hour, double Seconds)> Hours(long start, long end)
    {
        const long size = TimeSpan.TicksPerHour;
        for (var hour = start / size * size; hour < end && start < end; hour += size)
            yield return (hour, (Math.Min(hour + size, end) - Math.Max(start, hour)) / (double)TimeSpan.TicksPerSecond);
    }

    private static int Weekday(DateTime hour) => (int)hour.DayOfWeek == 0 ? 7 : (int)hour.DayOfWeek;

    private static List<BucketSqlRow> LocalBuckets(List<SpanRow> spans, long offset, string[] kinds)
    {
        var buckets = new Dictionary<(string Kind, string Key), double>();
        foreach (var span in spans)
        foreach (var (hour, seconds) in Hours(span.Start + offset, span.End + offset))
        {
            var at = new DateTime(hour);
            foreach (var kind in kinds)
            {
                var key = kind switch
                {
                    "year" => at.ToString("yyyy", CultureInfo.InvariantCulture),
                    "month" => at.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    "week" => FormattableString.Invariant($"{ISOWeek.GetYear(at):0000}-W{ISOWeek.GetWeekOfYear(at):00}"),
                    "day" => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    "weekday" => Weekday(at).ToString(CultureInfo.InvariantCulture),
                    "hour" => at.ToString("HH", CultureInfo.InvariantCulture),
                    "cell" => FormattableString.Invariant($"{Weekday(at)} {at.Hour:00}"),
                    _ => throw new ArgumentOutOfRangeException(nameof(kinds)),
                };
                buckets[(kind, key)] = buckets.GetValueOrDefault((kind, key)) + seconds;
            }
        }
        return buckets.OrderBy(b => b.Key.Kind).ThenBy(b => b.Key.Key)
            .Select(b => new BucketSqlRow { Kind = b.Key.Kind, Key = b.Key.Key, Seconds = b.Value }).ToList();
    }

    private static List<HourOfWeekSqlRow> LocalHeatmap(List<SpanRow> sessions, TimeWindow window, long offset, int chosen)
    {
        var online = new Dictionary<long, HashSet<string>>();
        foreach (var session in sessions)
        foreach (var (hour, _) in Hours(session.Start + offset, session.End + offset))
        {
            if (!online.TryGetValue(hour, out var ids)) online[hour] = ids = [];
            ids.Add(session.Id);
        }
        return Hours(window.From.UtcTicks + offset, window.To.UtcTicks + offset)
            .GroupBy(h => (Day: Weekday(new DateTime(h.Hour)), new DateTime(h.Hour).Hour))
            .Select(g =>
            {
                var counts = g.Select(h => online.GetValueOrDefault(h.Hour)?.Count ?? 0).ToList();
                return new HourOfWeekSqlRow
                {
                    Weekday = g.Key.Day, Hour = g.Key.Hour, Occurrences = counts.Count,
                    AverageFriends = counts.Average(), MostFriends = counts.Max(), TimesAllOnline = counts.Count(n => n >= chosen),
                };
            }).ToList();
    }

    private const string LocalCoPresence = LocalTogether + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName", (f.id IS NOT NULL) AS "IsFriend",
               COALESCE(sum((t.ends_at - t.starts_at) / 10000000.0), 0) AS "Seconds",
               count(DISTINCT (t.starts_at + {4}) / 864000000000) AS "SharedDays",
               count(*) AS "Encounters",
               utc_iso(max(t.ends_at)) AS "LastSeenTogether",
               (count(*) OVER ()) AS "Total"
        FROM together t
        JOIN instances i ON i.location = t.instance_location
        JOIN users u ON u.id = t.user_id
        LEFT JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = t.user_id AND f.ended_at IS NULL
        WHERE ({5} = '' OR i.world_id = {5})
          AND ({6} = 0 OR ({6} = 1 AND f.id IS NOT NULL) OR ({6} = 2 AND f.id IS NULL))
        GROUP BY t.user_id, u.display_name, f.id

        """;

    private const string LocalFading = LocalTogether + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName",
               sum(max((t.ends_at - max(t.starts_at, {5})) / 10000000.0, 0)) AS "Seconds",
               sum(max((min(t.ends_at, {5}) - t.starts_at) / 10000000.0, 0)) AS "PreviousSeconds",
               utc_iso(max(t.ends_at)) AS "LastSeenTogether",
               (count(*) OVER ()) AS "Total"
        FROM together t
        JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = t.user_id AND f.ended_at IS NULL
        JOIN users u ON u.id = t.user_id
        GROUP BY t.user_id, u.display_name
        HAVING sum(max((min(t.ends_at, {5}) - t.starts_at) / 10000000.0, 0)) >= {6}
           AND sum(max((t.ends_at - max(t.starts_at, {5})) / 10000000.0, 0))
             < sum(max((min(t.ends_at, {5}) - t.starts_at) / 10000000.0, 0))
        ORDER BY sum(max((min(t.ends_at, {5}) - t.starts_at) / 10000000.0, 0))
               - sum(max((t.ends_at - max(t.starts_at, {5})) / 10000000.0, 0)) DESC, t.user_id
        LIMIT {7}
        """;

    private const string LocalCompanions = LocalTogether + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName", (f.id IS NOT NULL) AS "IsFriend",
               COALESCE(sum(max((min(t.ends_at, x.ends_at) - max(t.starts_at, x.starts_at)) / 10000000.0, 0)), 0) AS "Seconds",
               count(DISTINCT (max(t.starts_at, x.starts_at) + {4}) / 864000000000) AS "SharedDays",
               count(DISTINCT t.instance_location) AS "Instances",
               utc_iso(max(min(t.ends_at, x.ends_at))) AS "LastSeenTogether",
               (count(*) OVER ()) AS "Total"
        FROM together x
        JOIN together t ON t.instance_location = x.instance_location AND t.user_id <> x.user_id
            AND t.starts_at <= x.ends_at AND t.ends_at >= x.starts_at
        JOIN users u ON u.id = t.user_id
        LEFT JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = t.user_id AND f.ended_at IS NULL
        WHERE x.user_id = {5}
        GROUP BY t.user_id, u.display_name, f.id
        ORDER BY "SharedDays" DESC, "Seconds" DESC, t.user_id
        LIMIT {6}
        """;

    private const string LocalRecall = LocalTogether + """
        , hits AS (
            SELECT t.user_id, i.world_id, t.starts_at, t.ends_at
            FROM together t
            JOIN instances i ON i.location = t.instance_location
            JOIN users u ON u.id = t.user_id
            LEFT JOIN worlds w ON w.id = i.world_id
            WHERE ({5} = '' OR u.display_name LIKE {5} ESCAPE '\'
                   OR EXISTS (SELECT 1 FROM user_display_name_changes c WHERE c.user_id = t.user_id AND c.previous_display_name LIKE {5} ESCAPE '\'))
              AND ({6} = '' OR i.world_id = {6})
              AND ({7} = '' OR w.name LIKE {7} ESCAPE '\')
              AND ({8} = '' OR (t.user_id <> {8} AND EXISTS (
                    SELECT 1 FROM together x
                    WHERE x.user_id = {8} AND x.instance_location = t.instance_location AND x.starts_at <= t.ends_at AND x.ends_at >= t.starts_at)))
        ),
        people AS (
            SELECT h.user_id, count(*) AS encounters, COALESCE(sum((h.ends_at - h.starts_at) / 10000000.0), 0) AS seconds,
                   min(h.starts_at) AS first_seen, max(h.ends_at) AS last_seen, (count(*) OVER ()) AS total
            FROM hits h
            GROUP BY h.user_id
            ORDER BY max(h.ends_at) DESC, h.user_id
            LIMIT {9}
        ),
        places AS (
            SELECT h.user_id, h.world_id, max(h.ends_at) AS last_at,
                   row_number() OVER (PARTITION BY h.user_id ORDER BY max(h.ends_at) DESC, h.world_id) AS place
            FROM hits h
            JOIN people p ON p.user_id = h.user_id
            GROUP BY h.user_id, h.world_id
        )
        SELECT p.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), p.user_id) AS "DisplayName", (f.id IS NOT NULL) AS "IsFriend",
               p.encounters AS "Encounters", p.seconds AS "Seconds", utc_iso(p.first_seen) AS "FirstSeen", utc_iso(p.last_seen) AS "LastSeen", p.total AS "Total",
               l.world_id AS "WorldId", COALESCE(NULLIF(w.name, ''), l.world_id) AS "WorldName", utc_iso(l.last_at) AS "WorldLastAt"
        FROM people p
        JOIN users u ON u.id = p.user_id
        LEFT JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = p.user_id AND f.ended_at IS NULL
        LEFT JOIN places l ON l.user_id = p.user_id AND l.place <= 2
        LEFT JOIN worlds w ON w.id = l.world_id
        ORDER BY p.last_seen DESC, p.user_id, l.place
        """;

    private const string LocalEncounters = LocalTogether + """
        SELECT t.user_id AS "UserId", count(*) AS "Encounters", utc_iso(max(t.ends_at)) AS "LastSeen"
        FROM together t
        WHERE t.user_id IN (SELECT value FROM json_each({5}))
        GROUP BY t.user_id
        """;
}
