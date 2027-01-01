using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Activity;

/// <summary>Someone an account knows itself: a current friend, or a player its own game log saw.</summary>
public sealed record SeenPerson(string UserId, string DisplayName, bool IsFriend, string MatchedOn, int Encounters, DateTimeOffset? LastSeen);

/// <summary>What a name or id comes down to among the people an account knows itself.</summary>
public closed record SeenPersonMatch
{
    public sealed record One(SeenPerson Person) : SeenPersonMatch;

    /// <summary>Several fit and none stands out, best known first. <paramref name="More"/> says others fit too.</summary>
    public sealed record Several(IReadOnlyList<SeenPerson> People, bool More) : SeenPersonMatch;

    /// <summary>Nobody the account knows. Whether the server has stored such a user for another account is not told.</summary>
    public sealed record Nobody : SeenPersonMatch;
}

// The reads for a caller bound to one account. The users, their earlier names and the memos are
// stored once for every account on the server, so a search over them tells one account who another
// one met. These look only among the account's own friends and the players its own game log saw,
// by the name they have now.
public sealed partial class ActivityQueries
{
    private const int MostChoices = 10;

    private static bool IsUserId(string? text) => text is not null && text.StartsWith("usr_", StringComparison.Ordinal);

    /// <summary>
    /// The people the account was in an instance with, newest meeting first, as
    /// <see cref="RecallAsync"/> finds them but without the names they had before.
    /// <paramref name="user"/> is a usr_ id or part of a name, or null for everyone.
    /// </summary>
    public async Task<RecallResult> SeenAsync(string accountId, TimeWindow window, string? user, Audience audience, int limit, CancellationToken ct)
    {
        var rows = await SeenRowsAsync(accountId, window, user, string.IsNullOrEmpty(user) ? "" : LikePattern.Containing(user), audience, limit, ct);
        return Recall(window, rows, await CoverageAsync(accountId, window, ct));
    }

    private Task<List<RecallSqlRow>> SeenRowsAsync(string accountId, TimeWindow window, string? user, string pattern, Audience audience, int limit, CancellationToken ct) =>
        RecallRowsAsync(accountId, window, IsUserId(user) ? "" : pattern, "", null, limit, ct, IsUserId(user) ? user : null, earlierNames: false, audience);

    /// <summary>
    /// The one person a usr_ id or a name means to the account. A name that is someone's whole name
    /// goes before one that is part of it. Among several, the only friend is taken, or the one the
    /// game log saw at least three times as often as the next; otherwise the caller has to choose.
    /// </summary>
    public async Task<SeenPersonMatch> FindSeenAsync(string accountId, string text, CancellationToken ct)
    {
        var (pool, more) = await PoolAsync(accountId, text, LikePattern.Exactly(text), ct);
        if (pool.Count == 0 && !IsUserId(text)) (pool, more) = await PoolAsync(accountId, text, LikePattern.Containing(text), ct);
        if (pool.Count == 0) return new SeenPersonMatch.Nobody();
        if (pool.Count == 1) return new SeenPersonMatch.One(pool[0]);
        if (!more)
        {
            var friends = pool.Where(p => p.IsFriend).ToList();
            if (friends.Count == 1) return new SeenPersonMatch.One(friends[0]);
            if (pool[0].Encounters > 0 && pool[0].Encounters >= 3 * pool[1].Encounters) return new SeenPersonMatch.One(pool[0]);
        }
        return new SeenPersonMatch.Several(pool.Take(MostChoices).ToList(), more || pool.Count > MostChoices);
    }

    private async Task<(List<SeenPerson> People, bool More)> PoolAsync(string accountId, string text, string pattern, CancellationToken ct)
    {
        var now = Now;
        var ever = new TimeWindow(DateTimeOffset.UnixEpoch, now, 0, "all time");
        var met = await SeenRowsAsync(accountId, ever, text, pattern, Audience.Everyone, MaxLimit, ct);
        // A friend the account never met in the game is still someone it can ask about.
        var current = db.Friendships.AsNoTracking().CurrentOf(accountId);
        var friends = await (IsUserId(text)
                ? current.Where(f => f.FriendUserId == text)
                : current.Where(f => EF.Functions.ILike(f.Friend.DisplayName, pattern, LikePattern.Escape)))
            .OrderBy(f => f.FriendUserId).Take(MaxLimit + 1)
            .Select(f => new { f.FriendUserId, f.Friend.DisplayName }).ToListAsync(ct);

        var people = met.DistinctBy(r => r.UserId).Select(r => new SeenPerson(r.UserId, r.DisplayName, r.IsFriend, MatchedOn(r.UserId, r.DisplayName, text), r.Encounters, r.LastSeen)).ToList();
        var known = people.Select(p => p.UserId).ToHashSet(StringComparer.Ordinal);
        people.AddRange(friends.Where(f => !known.Contains(f.FriendUserId))
            .Select(f => new SeenPerson(f.FriendUserId, f.DisplayName, true, MatchedOn(f.FriendUserId, f.DisplayName, text), 0, null)));
        return (people.OrderByDescending(p => p.Encounters).ThenByDescending(p => p.IsFriend).ThenBy(p => p.UserId, StringComparer.Ordinal).ToList(),
            met.Count > 0 && met[0].Total > MaxLimit || friends.Count > MaxLimit);
    }

    private static string MatchedOn(string id, string name, string text) =>
        id == text ? "id"
        : name.Equals(text, StringComparison.OrdinalIgnoreCase) ? "name"
        : name.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? "namePrefix"
        : "nameContains";
}
