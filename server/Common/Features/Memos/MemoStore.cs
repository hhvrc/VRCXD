using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Friends;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Memos;

/// <summary>A memo as stored.</summary>
public sealed record StoredMemo(string Memo, DateTimeOffset UpdatedAt);

/// <summary>What copying texts into user memos did, per user.</summary>
/// <param name="Copied">Memos written: new ones, and ones the text was added to the end of.</param>
/// <param name="Unchanged">Memos that already held the text.</param>
/// <param name="TooLong">Users left alone because memo and text together pass the memo's limit.</param>
public sealed record MemoCopyResult(int Copied, int Unchanged, string[] TooLong);

/// <summary>
/// VRCX's own memos on users, worlds and avatars: local data, VRChat never sees it. The memo
/// endpoints and the MCP memo tools both read and write through here. Every kind follows one
/// rule: an empty memo removes it, whether or not the user, world or avatar was seen, and a memo
/// that is not there reads as empty.
/// </summary>
public sealed class MemoStore(VrcxContext db, FriendWriter friends)
{
    /// <summary>The longest memo the API takes on a user.</summary>
    public const int MaxUserMemoLength = 16384;

    /// <summary>The memo on a user, or null when there is none.</summary>
    public Task<StoredMemo?> GetUserMemoAsync(string userId, CancellationToken cancellationToken) =>
        db.UserMemos.AsNoTracking().Where(m => m.UserId == userId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The memo on a world, or null when there is none.</summary>
    public Task<StoredMemo?> GetWorldMemoAsync(string worldId, CancellationToken cancellationToken) =>
        db.WorldMemos.AsNoTracking().Where(m => m.WorldId == worldId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The memo on an avatar, or null when there is none.</summary>
    public Task<StoredMemo?> GetAvatarMemoAsync(string avatarId, CancellationToken cancellationToken) =>
        db.AvatarMemos.AsNoTracking().Where(m => m.AvatarId == avatarId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Write (or replace) the memo on a user: the memo as stored, null when an empty one removed it.</summary>
    public async Task<Result<StoredMemo?>> SetUserMemoAsync(string userId, string text, CancellationToken cancellationToken)
    {
        // The user's memo shows on the friend rows, so it is removed through the friends' writer
        // with the change tracker, which announces the rows, never by a bulk delete.
        if (string.IsNullOrWhiteSpace(text))
        {
            await DeleteUserMemoAsync(userId, cancellationToken);
            return (StoredMemo?)null;
        }
        if (!await db.Users.AnyAsync(u => u.Id == userId, cancellationToken)) return UserError.UserNotFound;
        return await WriteAsync(db.UserMemos, m => m.UserId == userId, () => new UserMemo { UserId = userId, Memo = text }, (m, at) => (m.Memo, m.UpdatedAt) = (text, at), text, cancellationToken);
    }

    public Task DeleteUserMemoAsync(string userId, CancellationToken cancellationToken) =>
        friends.DeleteMemoAsync(db, userId, cancellationToken);

    /// <summary>
    /// Keeps each text in its user's memo without losing anything: a user with no memo gets the
    /// text, and a memo gets it on a line of its own at the end, so its first line, which is the
    /// friend's nickname, stays. A memo that already holds the text as whole lines is left alone,
    /// so doing it again changes nothing. One read and one save however many there are, through
    /// the change tracker, which announces the friend rows.
    /// </summary>
    /// <param name="texts">The text to keep, by user id. Every user must be stored.</param>
    /// <param name="cancellationToken"></param>
    public async Task<MemoCopyResult> AppendUserMemosAsync(IReadOnlyDictionary<string, string> texts, CancellationToken cancellationToken)
    {
        var ids = texts.Keys.ToArray();
        var memos = await db.UserMemos.Where(m => ids.Contains(m.UserId)).ToDictionaryAsync(m => m.UserId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var copied = 0;
        var unchanged = 0;
        List<string> tooLong = [];
        foreach (var (userId, text) in texts)
        {
            memos.TryGetValue(userId, out var memo);
            var kept = string.IsNullOrWhiteSpace(memo?.Memo) ? null : memo.Memo;
            if (kept is not null && ContainsNote(kept, text))
            {
                unchanged++;
                continue;
            }
            var written = kept is null ? text : $"{kept}\n{text}";
            if (written.Length > MaxUserMemoLength)
            {
                tooLong.Add(userId);
                continue;
            }
            if (memo is null) db.UserMemos.Add(new UserMemo { UserId = userId, Memo = written, UpdatedAt = now });
            else (memo.Memo, memo.UpdatedAt) = (written, now);
            copied++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return new MemoCopyResult(copied, unchanged, [.. tooLong]);
    }

    public static bool ContainsNote(string memo, string note) => Lines(memo).Contains(Lines(note), StringComparison.Ordinal);

    /// <summary>The text between line breaks, whichever kind they are, so a match is of whole lines.</summary>
    private static string Lines(string text) => $"\n{text.ReplaceLineEndings("\n")}\n";

    /// <summary>Write the memo on a world: the memo as stored, null when an empty one removed it.</summary>
    public async Task<Result<StoredMemo?>> SetWorldMemoAsync(string worldId, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            await db.WorldMemos.Where(m => m.WorldId == worldId).ExecuteDeleteAsync(cancellationToken);
            return (StoredMemo?)null;
        }
        if (!await db.Worlds.AnyAsync(w => w.Id == worldId, cancellationToken)) return WorldError.WorldNotFound;
        return await WriteAsync(db.WorldMemos, m => m.WorldId == worldId, () => new WorldMemo { WorldId = worldId, Memo = text }, (m, at) => (m.Memo, m.UpdatedAt) = (text, at), text, cancellationToken);
    }

    /// <summary>Write the memo on an avatar: the memo as stored, null when an empty one removed it.</summary>
    public async Task<Result<StoredMemo?>> SetAvatarMemoAsync(string avatarId, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            await db.AvatarMemos.Where(m => m.AvatarId == avatarId).ExecuteDeleteAsync(cancellationToken);
            return (StoredMemo?)null;
        }
        if (!await db.Avatars.AnyAsync(a => a.Id == avatarId, cancellationToken)) return AvatarError.AvatarNotFound;
        return await WriteAsync(db.AvatarMemos, m => m.AvatarId == avatarId, () => new AvatarMemo { AvatarId = avatarId, Memo = text }, (m, at) => (m.Memo, m.UpdatedAt) = (text, at), text, cancellationToken);
    }

    /// <summary>Creates or replaces one memo row; the three kinds differ only in their tables.</summary>
    private async Task<StoredMemo> WriteAsync<TMemo>(DbSet<TMemo> memos, Expression<Func<TMemo, bool>> ofIt, Func<TMemo> create,
        Action<TMemo, DateTimeOffset> write, string text, CancellationToken cancellationToken) where TMemo : class
    {
        var memo = await memos.FirstOrDefaultAsync(ofIt, cancellationToken);
        if (memo is null)
        {
            memo = create();
            memos.Add(memo);
        }
        var now = DateTimeOffset.UtcNow;
        write(memo, now);
        await db.SaveChangesAsync(cancellationToken);
        return new StoredMemo(text, now);
    }
}
