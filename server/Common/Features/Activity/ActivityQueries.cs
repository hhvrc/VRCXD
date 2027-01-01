using System.Globalization;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Activity;

/// <summary>
/// The social aggregates: answers worked out in SQL from what the server already stores, for the
/// Activity page and for the MCP tools, which call the same methods. Nothing here asks VRChat.
/// <para>
/// Time with other players comes from the game log, read through <see cref="GameLogScope"/> so an
/// account only counts what its own PC saw. Friends being online comes from the presence events
/// the VRChat connection recorded. Both only know what was observed, and every result says so in
/// its caveats.
/// </para>
/// <para>
/// The statements that cut stays to their overlap, split them into the caller's local hours or
/// find runs of days are written as SQL: they need window functions, interval arithmetic and
/// generate_series, which LINQ has no form for. Their parameters are positional and the same in
/// every statement (see <see cref="GameLogScope.OwnStaysSql"/>); the fragments joined into them
/// are constants, so no caller's text is ever part of the SQL.
/// </para>
/// </summary>
public sealed partial class ActivityQueries(VrcxContext db, TimeProvider time)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;

    private const string With = "WITH " + GameLogScope.OwnStaysSql + ",\n" + GameLogScope.TogetherSql + "\n";

    /// <summary>The server's clock, which the windows are read against.</summary>
    public DateTimeOffset Now => time.GetUtcNow();

    private static int Limit(int limit) => Math.Clamp(limit <= 0 ? DefaultLimit : limit, 1, MaxLimit);

    private static long Ms(double seconds) => (long)Math.Round(seconds * 1000);

    // GameLogScope reserves positions 0–4. Only the query that owns the remaining
    // placeholders supplies their values, in the database's storage format.
    private object[] WindowParameters(string accountId, TimeWindow window) =>
        db.Database.IsSqlite()
            ? [accountId, window.From.UtcTicks, window.To.UtcTicks, Now.UtcTicks, OffsetTicks(window)]
            : [accountId, window.From, window.To, Now, window.UtcOffsetMinutes];

    /// <summary>The window a caller asked for, read against the server's clock. See <see cref="TimeWindow.Parse"/>.</summary>
    public Result<TimeWindow> Window(string? text, DateTimeOffset? from, DateTimeOffset? to, int? days, int utcOffsetMinutes, string fallback = "30d") =>
        TimeWindow.Parse(text, from, to, days, utcOffsetMinutes, time.GetUtcNow(), fallback);

    /// <summary>The same, but null when the caller gave no period at all.</summary>
    public Result<TimeWindow?> GivenWindow(string? text, DateTimeOffset? from, DateTimeOffset? to, int? days, int utcOffsetMinutes) =>
        TimeWindow.Given(text, from, to, days, utcOffsetMinutes, time.GetUtcNow());

    /// <summary>The audience by name: friends, non-friends (nonFriends, strangers) or everyone.</summary>
    public static Audience? ParseAudience(string? text) => (text ?? "").Trim().ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal) switch
    {
        "" or "everyone" or "all" => Audience.Everyone,
        "friends" or "friend" => Audience.Friends,
        "nonfriends" or "nonfriend" or "strangers" or "others" => Audience.NonFriends,
        _ => null,
    };

    /// <summary>How co-presence is ranked, by name: true for shared days (days, sharedDays), false for time (the default); null when not understood.</summary>
    public static bool? ParseOrderByDays(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "time" => false,
        "days" or "shareddays" => true,
        _ => null,
    };

    /// <summary>A duration as a person says it: 12 h 30 min, 45 min, 0 min.</summary>
    public static string Human(long ms)
    {
        var minutes = (long)Math.Round(ms / 60000.0);
        return minutes >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h {minutes % 60} min")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes} min");
    }

    private sealed class CoverageRow
    {
        public DateTimeOffset? GameLogSince { get; set; }
        public DateTimeOffset? PresenceSince { get; set; }
    }

    private const string CoverageSql = """
        SELECT (SELECT min(v.joined_at) FROM stored_instance_visits v WHERE v.user_id = {0} AND v.source = 'game_log') AS "GameLogSince",
               (SELECT min(p.at) FROM presence_events p) AS "PresenceSince"
        """;

    /// <summary>Since when the account has a game log, and since when the server has presence events: what the caveats quote.</summary>
    private async Task<CoverageRow> CoverageAsync(string accountId, TimeWindow window, CancellationToken ct) =>
        db.Database.IsSqlite()
            ? await LocalCoverageAsync(accountId, ct)
            : (await db.Database.SqlQueryRaw<CoverageRow>(CoverageSql, WindowParameters(accountId, window)).ToListAsync(ct)).Single();

    private static List<string> GameLogCaveats(CoverageRow coverage, TimeWindow window)
    {
        var caveats = new List<string>
        {
            "Only time the game log observed is counted: the VRCXD agent has to be running on the account's PC while it plays.",
        };
        if (coverage.GameLogSince is not { } since) caveats.Add("No game log is stored for this account, so nothing was observed, which is not the same as nothing happened.");
        else if (since > window.From) caveats.Add($"The game log starts on {window.LocalDate(since)}; nothing before that is counted.");
        return caveats;
    }

    private static List<string> PresenceCaveats(CoverageRow coverage, TimeWindow window)
    {
        var caveats = new List<string>
        {
            "Only what the server observed while it was running and logged in is counted; a friend VRChat shows as offline or who hides their status is not seen.",
        };
        if (coverage.PresenceSince is not { } since) caveats.Add("No presence has been recorded yet.");
        else if (since > window.From) caveats.Add($"Pipeline data starts on {window.LocalDate(since)}; nothing before that is counted.");
        return caveats;
    }

    private sealed class CoPresenceSqlRow
    {
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsFriend { get; set; }
        public double Seconds { get; set; }
        public int SharedDays { get; set; }
        public int Encounters { get; set; }
        public DateTimeOffset LastSeenTogether { get; set; }
        public int Total { get; set; }
    }

    // {5} a world id or '' for every world, {6} the audience (0 everyone, 1 friends, 2 everyone else), {7} the row limit.
    private const string CoPresenceSql = With + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName", (f.id IS NOT NULL) AS "IsFriend",
               COALESCE(sum(EXTRACT(EPOCH FROM (t.ends_at - t.starts_at))), 0)::float8 AS "Seconds",
               count(DISTINCT ((t.starts_at AT TIME ZONE 'UTC') + make_interval(mins => {4}))::date)::int AS "SharedDays",
               count(*)::int AS "Encounters",
               max(t.ends_at) AS "LastSeenTogether",
               (count(*) OVER ())::int AS "Total"
        FROM together t
        JOIN instances i ON i.location = t.instance_location
        JOIN users u ON u.id = t.user_id
        LEFT JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = t.user_id AND f.ended_at IS NULL
        WHERE ({5} = '' OR i.world_id = {5})
          AND ({6} = 0 OR ({6} = 1 AND f.id IS NOT NULL) OR ({6} = 2 AND f.id IS NULL))
        GROUP BY t.user_id, u.display_name, f.id

        """;

    private const string ByTime = """ORDER BY "Seconds" DESC, "SharedDays" DESC, t.user_id LIMIT {7}""";
    private const string ByDays = """ORDER BY "SharedDays" DESC, "Seconds" DESC, t.user_id LIMIT {7}""";

    /// <summary>
    /// Who the account spent the most time with: for each player, the time their stays overlapped
    /// the account's own stays in the same instance, the number of the caller's days that happened
    /// on, and when they were last together. Ordered by time, or by days when
    /// <paramref name="byDays"/>: with <see cref="Audience.NonFriends"/> that is "people I keep
    /// running into". <paramref name="worldId"/> keeps it to one world.
    /// </summary>
    public async Task<CoPresenceResult> CoPresenceAsync(string accountId, TimeWindow window, Audience audience, string? worldId, bool byDays, int limit, CancellationToken ct)
    {
        var rows = await CoPresenceRowsAsync(accountId, window, audience, worldId, byDays, limit, ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        return CoPresence(window, audience, worldId, byDays, rows, GameLogCaveats(coverage, window));
    }

    private Task<List<CoPresenceSqlRow>> CoPresenceRowsAsync(string accountId, TimeWindow window, Audience audience, string? worldId, bool byDays, int limit, CancellationToken ct) =>
        db.Database.SqlQueryRaw<CoPresenceSqlRow>(
            db.Database.IsSqlite()
                ? (byDays ? LocalCoPresence + ByDays : LocalCoPresence + ByTime)
                : (byDays ? CoPresenceSql + ByDays : CoPresenceSql + ByTime),
            [.. WindowParameters(accountId, window), worldId?.Trim() ?? "", (int)audience, Limit(limit)]).ToListAsync(ct);

    private static CoPresenceResult CoPresence(TimeWindow window, Audience audience, string? worldId, bool byDays, List<CoPresenceSqlRow> rows, List<string> caveats)
    {
        var who = audience switch { Audience.Friends => "friends", Audience.NonFriends => "people who are not friends", _ => "people" };
        var total = rows.Count > 0 ? rows[0].Total : 0;
        var summary = rows.Count == 0
            ? $"The game log saw the account with no {who} in {window.Label}."
            : byDays
                ? $"In {window.Label} the account shared instances with {total} {who}; most often with {rows[0].DisplayName}, on {rows[0].SharedDays} days ({Human(Ms(rows[0].Seconds))})."
                : $"In {window.Label} the account shared instances with {total} {who}; most time with {rows[0].DisplayName}, {Human(Ms(rows[0].Seconds))} over {rows[0].SharedDays} days.";
        return new CoPresenceResult(window, audience.ToString(), byDays ? "sharedDays" : "time", string.IsNullOrWhiteSpace(worldId) ? null : worldId.Trim(), total,
            rows.Select(r => new CoPresenceRow(r.UserId, r.DisplayName, r.IsFriend, Ms(r.Seconds), r.SharedDays, r.Encounters, r.LastSeenTogether)).ToList(),
            summary, caveats);
    }

    private sealed class FadingSqlRow
    {
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public double Seconds { get; set; }
        public double PreviousSeconds { get; set; }
        public DateTimeOffset LastSeenTogether { get; set; }
        public int Total { get; set; }
    }

    // Run over both windows at once: {1} is the start of the window before, {5} the instant the two
    // meet, {6} the least seconds the window before must hold, {7} the row limit.
    private const string FadingSql = With + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName",
               sum(GREATEST(EXTRACT(EPOCH FROM (t.ends_at - GREATEST(t.starts_at, {5}))), 0))::float8 AS "Seconds",
               sum(GREATEST(EXTRACT(EPOCH FROM (LEAST(t.ends_at, {5}) - t.starts_at)), 0))::float8 AS "PreviousSeconds",
               max(t.ends_at) AS "LastSeenTogether",
               (count(*) OVER ())::int AS "Total"
        FROM together t
        JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = t.user_id AND f.ended_at IS NULL
        JOIN users u ON u.id = t.user_id
        GROUP BY t.user_id, u.display_name
        HAVING sum(GREATEST(EXTRACT(EPOCH FROM (LEAST(t.ends_at, {5}) - t.starts_at)), 0)) >= {6}
           AND sum(GREATEST(EXTRACT(EPOCH FROM (t.ends_at - GREATEST(t.starts_at, {5}))), 0))
             < sum(GREATEST(EXTRACT(EPOCH FROM (LEAST(t.ends_at, {5}) - t.starts_at)), 0))
        ORDER BY sum(GREATEST(EXTRACT(EPOCH FROM (LEAST(t.ends_at, {5}) - t.starts_at)), 0))
               - sum(GREATEST(EXTRACT(EPOCH FROM (t.ends_at - GREATEST(t.starts_at, {5}))), 0)) DESC, t.user_id
        LIMIT {7}
        """;

    /// <summary>
    /// Friends the account saw less of: those whose time together in the window is below their
    /// time together in the window of the same length before it, largest drop first. A friend
    /// needs <paramref name="minimumPreviousMinutes"/> in the earlier window to be ranked, so a
    /// chance meeting that did not repeat is not a friendship fading.
    /// </summary>
    public async Task<FadingFriendsResult> FadingFriendsAsync(string accountId, TimeWindow window, int minimumPreviousMinutes, int limit, CancellationToken ct)
    {
        var rows = await FadingRowsAsync(accountId, window, minimumPreviousMinutes, limit, ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        return Fading(window, minimumPreviousMinutes, rows, coverage);
    }

    private Task<List<FadingSqlRow>> FadingRowsAsync(string accountId, TimeWindow window, int minimumPreviousMinutes, int limit, CancellationToken ct)
    {
        var both = window with { From = window.Previous().From };
        var local = db.Database.IsSqlite();
        return db.Database.SqlQueryRaw<FadingSqlRow>(local ? LocalFading : FadingSql,
            [.. WindowParameters(accountId, both), local ? (object)window.From.UtcTicks : window.From,
                Math.Max(1, minimumPreviousMinutes) * 60.0, Limit(limit)]).ToListAsync(ct);
    }

    private static FadingFriendsResult Fading(TimeWindow window, int minimumPreviousMinutes, List<FadingSqlRow> rows, CoverageRow coverage)
    {
        var previous = window.Previous();
        var caveats = GameLogCaveats(coverage, previous);
        if (coverage.GameLogSince is { } since && since > previous.From)
            caveats.Add("The window before is not fully covered by the game log, so drops are understated.");
        caveats.Add("Less time in the same instance is all this measures; it says nothing about why.");
        var total = rows.Count > 0 ? rows[0].Total : 0;
        var summary = rows.Count == 0
            ? $"No friend with at least {minimumPreviousMinutes} min together in {previous.Label} was seen less in {window.Label}."
            : $"{total} friends were seen less in {window.Label} than in the period before; the largest drop is {rows[0].DisplayName}, from {Human(Ms(rows[0].PreviousSeconds))} to {Human(Ms(rows[0].Seconds))}.";
        return new FadingFriendsResult(window, previous, Math.Max(1, minimumPreviousMinutes) * 60000L, total,
            rows.Select(r => new FadingFriendRow(r.UserId, r.DisplayName, Ms(r.Seconds), Ms(r.PreviousSeconds), Ms(r.PreviousSeconds - r.Seconds), r.LastSeenTogether)).ToList(),
            summary, caveats);
    }

    private sealed class RecallSqlRow
    {
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsFriend { get; set; }
        public int Encounters { get; set; }
        public double Seconds { get; set; }
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public int Total { get; set; }
        public string? WorldId { get; set; }
        public string? WorldName { get; set; }
        public DateTimeOffset? WorldLastAt { get; set; }
    }

    // {5} an ILIKE pattern for the name or '', {6} a world id or '', {7} an ILIKE pattern for the
    // world's name or '', {8} the user who has to have been there too or '', {9} the row limit,
    // {10} the one user to look for or '', {11} 1 when a name someone had before counts, {12} the audience.
    private const string RecallSql = With + """
        , hits AS (
            SELECT t.user_id, i.world_id, t.starts_at, t.ends_at
            FROM together t
            JOIN instances i ON i.location = t.instance_location
            JOIN users u ON u.id = t.user_id
            LEFT JOIN worlds w ON w.id = i.world_id
            WHERE ({5} = '' OR u.display_name ILIKE {5}
                   OR ({11} = 1 AND EXISTS (SELECT 1 FROM user_display_name_changes c WHERE c.user_id = t.user_id AND c.previous_display_name ILIKE {5})))
              AND ({6} = '' OR i.world_id = {6})
              AND ({7} = '' OR w.name ILIKE {7})
              AND ({8} = '' OR (t.user_id <> {8} AND EXISTS (
                    SELECT 1 FROM together x
                    WHERE x.user_id = {8} AND x.instance_location = t.instance_location AND x.starts_at <= t.ends_at AND x.ends_at >= t.starts_at)))
              AND ({10} = '' OR t.user_id = {10})
              AND ({12} = 0 OR ({12} = 1) = EXISTS (
                    SELECT 1 FROM friendships k WHERE k.owner_user_id = {0} AND k.friend_user_id = t.user_id AND k.ended_at IS NULL))
        ),
        people AS (
            SELECT h.user_id, count(*)::int AS encounters, COALESCE(sum(EXTRACT(EPOCH FROM (h.ends_at - h.starts_at))), 0)::float8 AS seconds,
                   min(h.starts_at) AS first_seen, max(h.ends_at) AS last_seen, (count(*) OVER ())::int AS total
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
               p.encounters AS "Encounters", p.seconds AS "Seconds", p.first_seen AS "FirstSeen", p.last_seen AS "LastSeen", p.total AS "Total",
               l.world_id AS "WorldId", COALESCE(NULLIF(w.name, ''), l.world_id) AS "WorldName", l.last_at AS "WorldLastAt"
        FROM people p
        JOIN users u ON u.id = p.user_id
        LEFT JOIN friendships f ON f.owner_user_id = {0} AND f.friend_user_id = p.user_id AND f.ended_at IS NULL
        LEFT JOIN places l ON l.user_id = p.user_id AND l.place <= 2
        LEFT JOIN worlds w ON w.id = l.world_id
        ORDER BY p.last_seen DESC, p.user_id, l.place
        """;

    private Task<List<RecallSqlRow>> RecallRowsAsync(string accountId, TimeWindow window, string namePattern, string world, string? withUserId, int limit, CancellationToken ct,
        string? userId = null, bool earlierNames = true, Audience audience = Audience.Everyone)
    {
        var worldIsId = world.StartsWith("wrld_", StringComparison.Ordinal);
        return db.Database.SqlQueryRaw<RecallSqlRow>(db.Database.IsSqlite() ? LocalRecall : RecallSql,
            [.. WindowParameters(accountId, window), namePattern,
                worldIsId ? world : "", worldIsId || world.Length == 0 ? "" : LikePattern.Containing(world),
                withUserId?.Trim() ?? "", Limit(limit), userId ?? "", earlierNames ? 1 : 0, (int)audience]).ToListAsync(ct);
    }

    /// <summary>
    /// Finds people the account was in an instance with, by any mix of a part of their name (a
    /// name they had before counts), a world (its wrld_ id or part of its name), the window, and
    /// someone else who was there at the same time. Friends or not, newest meeting first, each
    /// with the two worlds the account last saw them in.
    /// </summary>
    public async Task<RecallResult> RecallAsync(string accountId, TimeWindow window, string? name, string? world, string? withUserId, int limit, CancellationToken ct)
    {
        name = name?.Trim() ?? "";
        world = world?.Trim() ?? "";
        var rows = await RecallRowsAsync(accountId, window, name.Length == 0 ? "" : LikePattern.Containing(name), world, withUserId, limit, ct);
        return Recall(window, rows, await CoverageAsync(accountId, window, ct));
    }

    private static RecallResult Recall(TimeWindow window, List<RecallSqlRow> rows, CoverageRow coverage)
    {
        var people = rows.GroupBy(r => r.UserId).Select(g =>
        {
            var first = g.First();
            return new RecallRow(first.UserId, first.DisplayName, first.IsFriend, first.Encounters, Ms(first.Seconds), first.FirstSeen, first.LastSeen,
                g.Where(r => r.WorldId is not null).Select(r => new RecallWorld(r.WorldId!, r.WorldName ?? r.WorldId!, r.WorldLastAt ?? first.LastSeen)).ToList());
        }).ToList();
        var total = rows.Count > 0 ? rows[0].Total : 0;
        var summary = people.Count == 0
            ? $"The game log saw nobody matching that in {window.Label}."
            : $"{total} people match in {window.Label}; the most recent is {people[0].DisplayName}, last seen {window.LocalDate(people[0].LastSeen)}"
              + (people[0].Worlds.Count > 0 ? $" in {people[0].Worlds[0].WorldName}." : ".");
        return new RecallResult(window, total, people, summary, GameLogCaveats(coverage, window));
    }

    private sealed class CompanionSqlRow
    {
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsFriend { get; set; }
        public double Seconds { get; set; }
        public int SharedDays { get; set; }
        public int Instances { get; set; }
        public DateTimeOffset LastSeenTogether { get; set; }
        public int Total { get; set; }
    }

    // {5} the user whose companions are asked for, {6} the row limit.
    private const string CompanionsSql = With + """
        SELECT t.user_id AS "UserId", COALESCE(NULLIF(u.display_name, ''), t.user_id) AS "DisplayName", (f.id IS NOT NULL) AS "IsFriend",
               COALESCE(sum(GREATEST(EXTRACT(EPOCH FROM (LEAST(t.ends_at, x.ends_at) - GREATEST(t.starts_at, x.starts_at))), 0)), 0)::float8 AS "Seconds",
               count(DISTINCT ((GREATEST(t.starts_at, x.starts_at) AT TIME ZONE 'UTC') + make_interval(mins => {4}))::date)::int AS "SharedDays",
               count(DISTINCT t.instance_location)::int AS "Instances",
               max(LEAST(t.ends_at, x.ends_at)) AS "LastSeenTogether",
               (count(*) OVER ())::int AS "Total"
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

    private Task<List<CompanionSqlRow>> CompanionRowsAsync(string accountId, TimeWindow window, string userId, int limit, CancellationToken ct) =>
        db.Database.SqlQueryRaw<CompanionSqlRow>(db.Database.IsSqlite() ? LocalCompanions : CompanionsSql,
            [.. WindowParameters(accountId, window), userId, Limit(limit)]).ToListAsync(ct);

    /// <summary>
    /// Who a user is most often seen with, in the instances the account was in with them: the
    /// time all three were there, on how many of the caller's days. It says nothing about where
    /// the user goes when the account is not there.
    /// </summary>
    public async Task<CompanionsResult> CompanionsAsync(string accountId, TimeWindow window, string userId, int limit, CancellationToken ct)
    {
        var rows = await CompanionRowsAsync(accountId, window, userId, limit, ct);
        var coverage = await CoverageAsync(accountId, window, ct);
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct) ?? userId;
        var caveats = GameLogCaveats(coverage, window);
        caveats.Add("Only instances the account was in itself are seen; who they are with elsewhere is unknown.");
        var total = rows.Count > 0 ? rows[0].Total : 0;
        var summary = rows.Count == 0
            ? $"The game log saw nobody together with {name} in {window.Label}."
            : $"In {window.Label} {name} was seen with {total} people; most often with {rows[0].DisplayName}, on {rows[0].SharedDays} days ({Human(Ms(rows[0].Seconds))}).";
        return new CompanionsResult(window, userId, name, total,
            rows.Select(r => new CompanionRow(r.UserId, r.DisplayName, r.IsFriend, Ms(r.Seconds), r.SharedDays, r.Instances, r.LastSeenTogether)).ToList(),
            summary, caveats);
    }

    private sealed class SharedTime
    {
        public string UserId { get; set; } = "";
        public double Hours { get; set; }
        public double RecentHours { get; set; }
        public int Encounters { get; set; }
    }

    private const string SharedTimeSql = With + """
        SELECT user_id AS "UserId", count(*)::int AS "Encounters",
               sum(extract(epoch FROM (ends_at - starts_at)))::float8 / 3600 AS "Hours",
               sum(extract(epoch FROM (ends_at - least(ends_at, greatest(starts_at, {6})))))::float8 / 3600 AS "RecentHours"
        FROM together WHERE user_id = ANY({5}) GROUP BY user_id
        """;

    private const string LocalSharedTime = LocalTogether + """
        SELECT user_id AS "UserId", count(*) AS "Encounters",
               sum((ends_at - starts_at) / 36000000000.0) AS "Hours",
               sum((ends_at - min(ends_at, max(starts_at, {6}))) / 36000000000.0) AS "RecentHours"
        FROM together WHERE user_id IN (SELECT value FROM json_each({5})) GROUP BY user_id
        """;

    private Task<List<SharedTime>> SharedTimeAsync(string accountId, string[] ids, DateTimeOffset now, DateTimeOffset recent, CancellationToken ct)
    {
        var local = db.Database.IsSqlite();
        var window = new TimeWindow(DateTimeOffset.UnixEpoch, now, 0, "all time");
        return db.Database.SqlQueryRaw<SharedTime>(local ? LocalSharedTime : SharedTimeSql,
            [.. WindowParameters(accountId, window), local ? System.Text.Json.JsonSerializer.Serialize(ids) : (object)ids,
                local ? (object)recent.UtcTicks : recent]).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<FriendWhereabouts>> RankOnlineAsync(string accountId, List<FriendWhereabouts> online, CancellationToken ct)
    {
        if (online.Count < 2) return online;
        var now = Now;
        var recent = now.AddDays(-30);
        var ids = online.Select(f => f.UserId).ToArray();
        var favorites = await FavoriteFriends.IdSetAsync(db, accountId, ct);
        var shared = (await SharedTimeAsync(accountId, ids, now, recent, ct)).ToDictionary(r => r.UserId);
        var invites = await db.Notifications
            .Where(n => n.OwnerUserId == accountId && n.CreatedAt >= recent && n.CreatedAt < now && InviteTypes.Contains(n.Type))
            .Select(n => new { Other = n.SenderUserId == accountId ? n.ReceiverUserId : n.SenderUserId, Sent = n.SenderUserId == accountId })
            .Where(n => n.Other != null && ids.Contains(n.Other))
            .GroupBy(n => n.Other!)
            .Select(g => new { Id = g.Key, Sent = g.Count(n => n.Sent), Received = g.Count(n => !n.Sent) })
            .ToDictionaryAsync(r => r.Id, ct);

        // Diminishing returns keep years of history or a burst of invites from drowning out recent play.
        double Score(FriendWhereabouts friend)
        {
            var seen = shared.GetValueOrDefault(friend.UserId);
            var messages = invites.GetValueOrDefault(friend.UserId);
            var mutual = Math.Min(messages?.Sent ?? 0, messages?.Received ?? 0);
            return 4 * Math.Log2(1 + (seen?.RecentHours ?? 0)) + Math.Log2(1 + (seen?.Hours ?? 0))
                + Math.Log2(1.0 + (seen?.Encounters ?? 0)) + Math.Min(3, mutual)
                + (friend.Joinable == FriendJoinable.Likely ? 0.5 : 0);
        }

        // Whereabouts already breaks ties by name and id. Rank the full list before MCP pages it.
        return online.OrderByDescending(f => favorites.Contains(f.UserId)).ThenByDescending(Score).ToList();
    }

    private sealed class EncounterSqlRow
    {
        public string UserId { get; set; } = "";
        public int Encounters { get; set; }
        public DateTimeOffset? LastSeen { get; set; }
    }

    // {5} the users to count.
    private const string EncountersSql = With + """
        SELECT t.user_id AS "UserId", count(*)::int AS "Encounters", max(t.ends_at) AS "LastSeen"
        FROM together t
        WHERE t.user_id = ANY({5})
        GROUP BY t.user_id
        """;

    private Task<List<EncounterSqlRow>> EncounterRowsAsync(string accountId, TimeWindow window, string[] userIds, CancellationToken ct)
    {
        var local = db.Database.IsSqlite();
        return db.Database.SqlQueryRaw<EncounterSqlRow>(local ? LocalEncounters : EncountersSql,
            [.. WindowParameters(accountId, window), local ? System.Text.Json.JsonSerializer.Serialize(userIds) : (object)userIds]).ToListAsync(ct);
    }

    /// <summary>
    /// How often the account's game log saw each of these users, ever, and when last: what tells two
    /// people with one name apart. With <paramref name="before"/>, only what it saw until then: the
    /// start of the stay the account is in now leaves that stay out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, EncounterCount>> EncountersAsync(string accountId, IReadOnlyCollection<string> userIds, CancellationToken ct, DateTimeOffset? before = null)
    {
        if (userIds.Count == 0) return new Dictionary<string, EncounterCount>();
        var ever = new TimeWindow(DateTimeOffset.UnixEpoch, before?.ToUniversalTime() ?? time.GetUtcNow(), 0, "all time");
        var rows = await EncounterRowsAsync(accountId, ever, userIds.ToArray(), ct);
        return rows.ToDictionary(r => r.UserId, r => new EncounterCount(r.UserId, r.Encounters, r.LastSeen));
    }

    /// <summary>
    /// A period in one answer, for a recap: the account's own activity, who it spent the most time
    /// with, the people who are not friends it met on the most days, friends it saw less of, and
    /// invites. The same statements as the single reads, and one coverage read for all of them.
    /// </summary>
    public async Task<PeriodSummaryResult> PeriodSummaryAsync(string accountId, TimeWindow window, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit <= 0 ? 10 : limit, 1, 50);
        var coverage = await CoverageAsync(accountId, window, ct);
        var caveats = GameLogCaveats(coverage, window);

        var own = await OwnActivityAsync(accountId, window, limit, coverage, ct);
        var most = CoPresence(window, Audience.Everyone, null, false, await CoPresenceRowsAsync(accountId, window, Audience.Everyone, null, false, limit, ct), caveats);
        var regulars = CoPresence(window, Audience.NonFriends, null, true, await CoPresenceRowsAsync(accountId, window, Audience.NonFriends, null, true, limit, ct), caveats);
        var fading = Fading(window, DefaultMinimumPreviousMinutes, await FadingRowsAsync(accountId, window, DefaultMinimumPreviousMinutes, limit, ct), coverage);
        var invites = await InviteCountsAsync(accountId, window, limit, ct);

        var summary = string.Join(" ", new[] { own.Summary, most.Summary, fading.Rows.Count > 0 ? fading.Summary : null, invites.Rows.Count > 0 ? invites.Summary : null }.OfType<string>());
        return new PeriodSummaryResult(window, own, most, regulars, fading, invites, summary, caveats);
    }

    public const int DefaultMinimumPreviousMinutes = 60;
}
