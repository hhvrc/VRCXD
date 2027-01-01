using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.GameLog;

/// <summary>
/// Whose game log a row is. The game-log tables hold what every PC reported and carry no owner:
/// another player's stay, a video, a portal or an event is stored once, with the instance and the
/// time. The original kept one game log per PC, so there the question never came up. Here a row
/// belongs to an account's game log when the account was in that instance at that time, which its
/// own stays (the game_log visits with its own user id) say. Two accounts that were in the same
/// instance at different times each see only what happened while they were there, and one
/// account's time with a friend does not count the stays another account's PC saw.
/// <para>
/// An own stay runs from its join to its leave. One the original stored no duration for, which the
/// import brings as a leave equal to the join, runs until the account's next stay began, as the
/// import's own pairing and UserActivityQueries.OwnStaysAsync read it. One still open runs until now,
/// whatever began after it: the account may be in two instances with two clients (upstream #1989),
/// and a stay the game never closed is closed when the account next enters one. A few seconds
/// either side are allowed, as the import allows when it pairs lines to stays.
/// </para>
/// <para>
/// What this cannot tell apart: a row with no instance (an event logged between instances) has
/// nothing to compare, and two accounts in the same instance at the same time share the rows
/// either PC stored. Telling those apart needs an owner on the rows.
/// </para>
/// </summary>
public static class GameLogScope
{
    private const double SlackSeconds = 5;

    /// <summary>The game-log stays not ended yet: who a PC sees in its instance now.</summary>
    public static IQueryable<InstanceVisit> OpenGameLogStays(this IQueryable<InstanceVisit> visits) =>
        visits.Where(v => v.Source == VisitSource.GameLog && v.LeftAt == null);

    /// <summary>The stays of other players that overlap a stay of the account in the same instance.</summary>
    public static IQueryable<InstanceVisit> SeenBy(this IQueryable<InstanceVisit> rows, IQueryable<InstanceVisit> visits, string accountId, Expression<Func<InstanceVisit, bool>>? or = null) =>
        rows.WhileThere(visits, accountId, v => v.InstanceLocation, v => v.JoinedAt, v => v.LeftAt, or);

    /// <summary>
    /// The rows that happened in an instance while the account was in it: from
    /// <paramref name="from"/> to <paramref name="to"/> (null while it is still going on; the same
    /// as <paramref name="from"/> for a moment) overlaps one of the account's own stays there.
    /// Rows matching <paramref name="or"/> are kept whatever the stays say.
    /// </summary>
    public static IQueryable<T> WhileThere<T>(
        this IQueryable<T> rows, IQueryable<InstanceVisit> visits, string accountId,
        Expression<Func<T, string?>> location, Expression<Func<T, DateTimeOffset>> from, Expression<Func<T, DateTimeOffset?>> to,
        Expression<Func<T, bool>>? or = null)
    {
        var own = visits.AsNoTracking().Where(v => v.UserId == accountId && v.Source == VisitSource.GameLog);
        Expression<Func<IQueryable<InstanceVisit>, string?, DateTimeOffset, DateTimeOffset?, bool>> there = (stays, where, start, end) =>
            stays.Any(m => m.InstanceLocation == where
                && (end == null || m.JoinedAt <= end.Value.AddSeconds(SlackSeconds))
                && ((m.LeftAt != null && m.LeftAt > m.JoinedAt && m.LeftAt.Value.AddSeconds(SlackSeconds) >= start)
                    || m.LeftAt == null
                    || (m.LeftAt <= m.JoinedAt && !stays.Any(n => n.JoinedAt > m.JoinedAt && n.JoinedAt <= start))));

        var row = Expression.Parameter(typeof(T), "row");
        var body = new Substitute(new Dictionary<ParameterExpression, Expression>
        {
            [there.Parameters[0]] = own.Expression,
            [there.Parameters[1]] = Bind(location, row),
            [there.Parameters[2]] = Bind(from, row),
            [there.Parameters[3]] = Bind(to, row),
        }).Visit(there.Body);
        if (or is not null) body = Expression.OrElse(Bind(or, row), body);
        return rows.Where(Expression.Lambda<Func<T, bool>>(body, row));
    }

    /// <summary>
    /// The same rule as SQL, for the aggregates over time (Common/Features/Activity) that need a
    /// window function and interval arithmetic LINQ has no form for. A common table expression
    /// <c>own</c>: the account's own game-log stays that began before the window's end, each with
    /// the instant it ended. A stay stored twice by a replayed log is one stay. One whose leave
    /// was never logged ends when the account's next stay began; the newest one or one still tracked by a client, if it is
    /// open, runs until now. Such a guessed end is at most a day after the join, so a stay the
    /// game crashed out of does not count as playing until the next time the game ran.
    /// <para>
    /// Parameters, by position, in every statement that uses it: {0} the account, {1} the
    /// window's start, {2} its end, {3} now, {4} the caller's offset from UTC in minutes.
    /// </para>
    /// </summary>
    public const string OwnStaysSql = """
        own AS (
            SELECT s.instance_location, s.joined_at,
                   CASE WHEN s.left_at IS NOT NULL THEN s.left_at
                        WHEN s.open AND EXISTS (
                            SELECT 1 FROM game_log_clients c, jsonb_array_elements(c.open_logs) AS log
                            WHERE log->>'accountId' = {0} AND log->>'location' = s.instance_location
                        ) THEN LEAST({3}, s.joined_at + interval '24 hours')
                        ELSE LEAST(COALESCE(s.next_at, CASE WHEN s.open THEN {3} ELSE s.joined_at END), s.joined_at + interval '24 hours')
                   END AS ends_at
            FROM (
                SELECT v.instance_location, v.joined_at,
                       min(v.left_at) FILTER (WHERE v.left_at > v.joined_at) AS left_at,
                       bool_or(v.left_at IS NULL) AS open,
                       lead(v.joined_at) OVER (ORDER BY v.joined_at) AS next_at
                FROM stored_instance_visits v
                WHERE v.user_id = {0} AND v.source = 'game_log' AND v.joined_at < {2}
                GROUP BY v.instance_location, v.joined_at
            ) s
        )
        """;

    /// <summary>
    /// After <see cref="OwnStaysSql"/>, a common table expression <c>together</c>: the time other
    /// players spent in an instance while the account was in it, inside the window. One row per
    /// stay of theirs and stay of the account that overlap, from the later of the two joins to the
    /// earlier of the two leaves, cut to the window: the overlap, not their whole stay. A stay of
    /// theirs with no leave yet ends with the account's own stay, and counts only when they joined
    /// during it, so one left open by a crash is not read as present ever after. A stay of theirs
    /// stored twice is one stay.
    /// </summary>
    public const string TogetherSql = """
        together AS (
            SELECT o.user_id, m.instance_location,
                   GREATEST(o.joined_at, m.joined_at, {1}) AS starts_at,
                   LEAST(min(o.left_at), m.ends_at, {2}) AS ends_at
            FROM own m
            JOIN stored_instance_visits o ON o.instance_location = m.instance_location AND o.source = 'game_log' AND o.user_id <> {0}
                AND o.joined_at <= m.ends_at
                AND ((o.left_at IS NULL AND o.joined_at >= m.joined_at - interval '5 seconds') OR o.left_at >= m.joined_at)
            WHERE m.ends_at >= {1}
            GROUP BY o.user_id, m.instance_location, o.joined_at, m.joined_at, m.ends_at
            HAVING LEAST(min(o.left_at), m.ends_at, {2}) >= GREATEST(o.joined_at, m.joined_at, {1})
        )
        """;

    private static Expression Bind(LambdaExpression selector, ParameterExpression row) =>
        new Substitute(new Dictionary<ParameterExpression, Expression> { [selector.Parameters[0]] = row }).Visit(selector.Body);

    private sealed class Substitute(Dictionary<ParameterExpression, Expression> map) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => map.GetValueOrDefault(node) ?? node;
    }
}
