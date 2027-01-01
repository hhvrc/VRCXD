using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notes;

/// <summary>One user the account keeps a VRChat note on, friend or not.</summary>
/// <param name="UserId">The user the note is on.</param>
/// <param name="DisplayName">Their stored display name.</param>
/// <param name="ThumbnailImageUrl">Their picture.</param>
/// <param name="Note">The VRChat note as last synced.</param>
/// <param name="Memo">VRCX's own memo on them, null when there is none.</param>
/// <param name="IsFriend">Whether they are the account's friend now.</param>
/// <param name="LastSeen">When the account's game log last had them in its instance, null when never.</param>
public sealed record NotedUser(
    string UserId, string DisplayName, string? ThumbnailImageUrl, string Note, string? Memo, bool IsFriend, DateTimeOffset? LastSeen);

/// <summary>
/// The account's VRChat notes as the sync stored them (upstream issue 1988): nothing here asks
/// VRChat.
/// </summary>
public sealed class NoteQueries(VrcxContext db)
{
    /// <summary>Every user with a note of the account's, by display name. Four queries however many there are.</summary>
    public async Task<NotedUser[]> ListAsync(string accountId, CancellationToken cancellationToken)
    {
        // An emptied note is kept as an empty row until the next sync drops it.
        var notes = await db.UserNotes.AsNoTracking()
            .Where(n => n.OwnerUserId == accountId && n.Note != "")
            .Select(n => new
            {
                n.TargetUserId,
                n.Note,
                n.Target.DisplayName,
                ThumbnailImageUrl = UserImage.Pick(n.Target.IconUrl, n.Target.CurrentAvatarThumbnailImageUrl, n.Target.CurrentAvatarImageUrl),
            })
            .ToListAsync(cancellationToken);
        var ids = notes.Select(n => n.TargetUserId).ToArray();
        var memos = await db.UserMemos.AsNoTracking().Where(m => ids.Contains(m.UserId))
            .ToDictionaryAsync(m => m.UserId, m => m.Memo, cancellationToken);
        var friends = (await db.Friendships.AsNoTracking().CurrentOf(accountId).Where(f => ids.Contains(f.FriendUserId))
            .Select(f => f.FriendUserId).ToListAsync(cancellationToken)).ToHashSet();
        var seen = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.Source == VisitSource.GameLog && ids.Contains(v.UserId))
            .SeenBy(db.InstanceVisits, accountId)
            .GroupBy(v => v.UserId)
            .Select(g => new { g.Key, LastSeen = g.Max(v => v.LeftAt ?? v.JoinedAt) })
            .ToDictionaryAsync(g => g.Key, g => (DateTimeOffset?)g.LastSeen, cancellationToken);

        return notes
            .Select(n => new NotedUser(n.TargetUserId, n.DisplayName, n.ThumbnailImageUrl, n.Note,
                memos.GetValueOrDefault(n.TargetUserId), friends.Contains(n.TargetUserId), seen.GetValueOrDefault(n.TargetUserId)))
            .OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.UserId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The account's notes on these users, by user id; users without one are left out.</summary>
    public Task<Dictionary<string, string>> NotesOnAsync(string accountId, string[] userIds, CancellationToken cancellationToken) =>
        db.UserNotes.AsNoTracking()
            .Where(n => n.OwnerUserId == accountId && n.Note != "" && userIds.Contains(n.TargetUserId))
            .ToDictionaryAsync(n => n.TargetUserId, n => n.Note, cancellationToken);
}
