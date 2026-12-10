using ModelContextProtocol;
using VRCX.Common.Features.Activity;
using VRCX.Common.Features.Users;
using VRCX.Common.Problems;

namespace VRCX.API.Mcp;

/// <summary>The user a tool worked on, echoed in its result so the caller sees which one a name was taken for.</summary>
public sealed record McpResolvedUser(string UserId, string DisplayName, bool? IsFriend, string MatchedOn);

public sealed record McpUserChoice(string UserId, string DisplayName, bool IsFriend, string MatchedOn, int EncounterCount, DateTimeOffset? LastSeen);

/// <summary>
/// A name that fits several stored users and gives no reason to pick one. The tool did nothing:
/// call it again with the userId of one of the candidates. encounterCount and lastSeen are how
/// often and when the account's game log last saw each of them.
/// </summary>
public sealed record McpDisambiguation(string Query, string Message, IReadOnlyList<McpUserChoice> Candidates);

/// <summary>Either the user, or the candidates to choose from.</summary>
public closed record McpUserResolution
{
    public sealed record Found(McpResolvedUser User) : McpUserResolution;
    public sealed record Unclear(McpDisambiguation Choices) : McpUserResolution;

    /// <summary>The candidates when the name was unclear, for a tool's needsDisambiguation; null when the user was found.</summary>
    public McpDisambiguation? Disambiguation => (this as Unclear)?.Choices;
}

/// <summary>
/// What an aggregate tool answers with: the account, the aggregate's result (its summary states
/// the answer, its caveats what the stored data cannot know), and the user a name argument was
/// taken for. When a name fits several users, result is null and needsDisambiguation lists them.
/// </summary>
public sealed record McpAggregate<T>(
    McpAccount Account, T? Result, McpResolvedUser? ResolvedUser = null, McpDisambiguation? NeedsDisambiguation = null, IReadOnlyList<McpResolvedUser>? ResolvedUsers = null)
    where T : class;

/// <summary>The texts and the parsing every tool with a period shares, so they all take the same forms.</summary>
public static class McpArgs
{
    public const string Account = "usr_ id or display name of the logged-in account; optional when only one account exists.";
    public const string Limit = "Rows to return, 1-200 (default 50).";
    public const string Offset = "Rows to skip, from a previous result's nextOffset.";
    public const string TimeWindow = "The period, instead of from/to: 7d, 30d, 24h, 2w, 6m, today, yesterday, this week, last week, this month, last month, this year, last year, 2026, 2026-10, 2026-10-05, or all. Calendar periods follow utcOffsetMinutes.";
    public const string From = "Start of the period as an instant (ISO 8601), instead of timeWindow.";
    public const string To = "End of the period as an instant (ISO 8601); now when only `from` is given.";
    public const string UtcOffset = "The user's offset from UTC in minutes (local time = UTC + offset; Berlin is 60 in winter, New York -300). Decides where calendar periods begin and which local hour, weekday and day things fall on. Default 0 (UTC).";
    public const string User = "usr_ id or display name. A name is looked up as find_user does; when it fits several users and none stands out, the result is needsDisambiguation with the candidates instead of an answer.";

    /// <summary>The period of an aggregate, or a tool error that says which forms are taken.</summary>
    public static TimeWindow Window(ActivityQueries activity, string? timeWindow, DateTimeOffset? from, DateTimeOffset? to, int utcOffsetMinutes, string fallback = "30d", int? days = null) =>
        activity.Window(timeWindow, from, to, days, utcOffsetMinutes, fallback) switch
        {
            VrcxProblem problem => throw new McpException(problem.Detail ?? problem.Title ?? "That period is not understood."),
            TimeWindow window => window,
        };

    /// <summary>The period of a list tool, or null when none was given.</summary>
    public static TimeWindow? GivenWindow(ActivityQueries activity, string? timeWindow, DateTimeOffset? from, DateTimeOffset? to, int utcOffsetMinutes, int? days = null) =>
        activity.GivenWindow(timeWindow, from, to, days, utcOffsetMinutes) switch
        {
            VrcxProblem problem => throw new McpException(problem.Detail ?? problem.Title ?? "That period is not understood."),
            TimeWindow window => window,
            null => null,
        };
}

/// <summary>
/// Turns a user argument into a stored user. A usr_ id is itself. A name goes through the query
/// behind find_user, and one candidate is taken without asking when it is the only one that
/// matches the name exactly, or the only current friend among them, or the account's game log saw
/// it at least three times as often as the next. Otherwise the caller gets the candidates and
/// chooses: the endpoint is stateless, so there is no asking back within a call.
/// </summary>
public sealed class McpUserResolver(UserQueries users, ActivityQueries activity)
{
    private const int CandidateLimit = 25;
    private const int ChoiceLimit = 10;

    /// <summary><paramref name="accountId"/> may be null for a usr_ id; a name needs the account whose friends and game log tell candidates apart.</summary>
    public async Task<McpUserResolution> ResolveAsync(string? accountId, string? user, string argument, CancellationToken cancellationToken)
    {
        var text = user?.Trim() ?? "";
        if (text.Length == 0) throw new McpException($"`{argument}` must be a usr_ id or a display name.");

        if (text.StartsWith("usr_", StringComparison.Ordinal))
        {
            var name = await users.DisplayNameAsync(text, cancellationToken)
                ?? throw new McpException($"This server has never seen {text}. Use find_user to search the stored users by name.");
            bool? isFriend = accountId is null ? null : (await users.FindAsync(accountId, text, 1, cancellationToken)).Candidates.FirstOrDefault()?.IsFriend;
            return new McpUserResolution.Found(new McpResolvedUser(text, name, isFriend, "id"));
        }

        if (accountId is null) throw new McpException($"`{argument}` is a name; pass `account` too, or a usr_ id from find_user.");
        var found = await users.FindAsync(accountId, text, CandidateLimit, cancellationToken);
        if (found.Candidates.Count == 0)
            throw new McpException($"No stored user matches \"{text}\". The server only knows users it has seen (friends, people met in instances, notification senders).");

        var exact = found.Candidates.Where(c => c.MatchedOn == "name").ToList();
        var pool = exact.Count > 0 ? exact : found.Candidates.ToList();
        if (pool.Count == 1 && (exact.Count == 1 || !found.Truncated)) return Resolved(pool[0]);
        var friends = pool.Where(c => c.IsFriend).ToList();
        if (friends.Count == 1) return Resolved(friends[0]);

        var seen = await activity.EncountersAsync(accountId, pool.Select(c => c.UserId).ToList(), cancellationToken);
        var ranked = pool.Select(c => (Candidate: c, Encounters: seen.GetValueOrDefault(c.UserId)))
            .OrderByDescending(c => c.Encounters?.Encounters ?? 0).ThenByDescending(c => c.Candidate.IsFriend).ToList();
        var most = ranked[0].Encounters?.Encounters ?? 0;
        var next = ranked.Count > 1 ? ranked[1].Encounters?.Encounters ?? 0 : 0;
        if (most > 0 && most >= 3 * next && (exact.Count > 0 || !found.Truncated)) return Resolved(ranked[0].Candidate);

        return new McpUserResolution.Unclear(new McpDisambiguation(text,
            $"\"{text}\" fits {(found.Truncated && exact.Count == 0 ? "more than " : "")}{pool.Count} stored users and none stands out. Nothing was read; call again with the userId of one of the candidates.",
            ranked.Take(ChoiceLimit).Select(c => new McpUserChoice(c.Candidate.UserId, c.Candidate.DisplayName, c.Candidate.IsFriend, c.Candidate.MatchedOn,
                c.Encounters?.Encounters ?? 0, c.Encounters?.LastSeen)).ToList()));
    }

    private static McpUserResolution Resolved(UserCandidate candidate) =>
        new McpUserResolution.Found(new McpResolvedUser(candidate.UserId, candidate.DisplayName, candidate.IsFriend, candidate.MatchedOn));
}
