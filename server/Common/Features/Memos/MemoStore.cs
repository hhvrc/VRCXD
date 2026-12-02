using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Memos;

/// <summary>What a memo write left behind. <see cref="Found"/> is false when the user, world or avatar was never seen.</summary>
public sealed record MemoWriteResult(bool Found, string Memo, DateTimeOffset? UpdatedAt);

/// <summary>A memo as stored.</summary>
public sealed record StoredMemo(string Memo, DateTimeOffset UpdatedAt);

/// <summary>
/// VRCX's own memos on users, worlds and avatars: local data, VRChat never sees it. The memo
/// endpoints and the MCP memo tools both read and write through here.
/// </summary>
public sealed class MemoStore(VrcxContext db, FriendWriter friends)
{
    /// <summary>The memo on a user, or null when there is none.</summary>
    public Task<StoredMemo?> GetUserMemoAsync(string userId, CancellationToken cancellationToken) =>
        db.UserMemos.AsNoTracking().Where(m => m.UserId == userId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The memo on a world, or null when there is none.</summary>
    public Task<StoredMemo?> GetWorldMemoAsync(string worldId, CancellationToken cancellationToken) =>
        db.WorldMemos.AsNoTracking().Where(m => m.WorldId == worldId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The memo on an avatar, or null when there is none.</summary>
    public Task<StoredMemo?> GetAvatarMemoAsync(string avatarId, CancellationToken cancellationToken) =>
        db.AvatarMemos.AsNoTracking().Where(m => m.AvatarId == avatarId).Select(m => new StoredMemo(m.Memo, m.UpdatedAt)).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Write (or replace) the memo on a user. An empty memo is stored as empty; <see cref="DeleteUserMemoAsync"/> removes it.</summary>
    public async Task<MemoWriteResult> SetUserMemoAsync(string userId, string text, CancellationToken cancellationToken)
    {
        if (!await db.Users.AnyAsync(u => u.Id == userId, cancellationToken)) return new MemoWriteResult(false, "", null);
        var memo = await db.UserMemos.FirstOrDefaultAsync(m => m.UserId == userId, cancellationToken);
        if (memo is null)
        {
            memo = new UserMemo { UserId = userId, Memo = text };
            db.UserMemos.Add(memo);
        }
        memo.Memo = text;
        memo.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return new MemoWriteResult(true, memo.Memo, memo.UpdatedAt);
    }

    public Task DeleteUserMemoAsync(string userId, CancellationToken cancellationToken) =>
        friends.DeleteMemoAsync(db, userId, cancellationToken);

    /// <summary>Write the memo on a world. An empty memo removes it, whether or not the world was seen.</summary>
    public Task<MemoWriteResult> SetWorldMemoAsync(string worldId, string text, CancellationToken cancellationToken) =>
        SetAsync(db.WorldMemos, m => m.WorldId == worldId, db.Worlds.Where(w => w.Id == worldId),
            () => new WorldMemo { WorldId = worldId, Memo = text }, (m, at) => (m.Memo, m.UpdatedAt) = (text, at), text, cancellationToken);

    /// <summary>Write the memo on an avatar. An empty memo removes it, whether or not the avatar was seen.</summary>
    public Task<MemoWriteResult> SetAvatarMemoAsync(string avatarId, string text, CancellationToken cancellationToken) =>
        SetAsync(db.AvatarMemos, m => m.AvatarId == avatarId, db.Avatars.Where(a => a.Id == avatarId),
            () => new AvatarMemo { AvatarId = avatarId, Memo = text }, (m, at) => (m.Memo, m.UpdatedAt) = (text, at), text, cancellationToken);

    /// <summary>
    /// A world's or an avatar's memo, which differ only in their tables: <paramref name="ofIt"/> picks the
    /// memo's row, <paramref name="content"/> is the world or avatar it is on.
    /// </summary>
    private async Task<MemoWriteResult> SetAsync<TMemo, TContent>(DbSet<TMemo> memos, Expression<Func<TMemo, bool>> ofIt, IQueryable<TContent> content,
        Func<TMemo> create, Action<TMemo, DateTimeOffset> write, string text, CancellationToken cancellationToken) where TMemo : class
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            await memos.Where(ofIt).ExecuteDeleteAsync(cancellationToken);
            return new MemoWriteResult(true, "", null);
        }
        if (!await content.AnyAsync(cancellationToken)) return new MemoWriteResult(false, "", null);
        var memo = await memos.FirstOrDefaultAsync(ofIt, cancellationToken);
        if (memo is null)
        {
            memo = create();
            memos.Add(memo);
        }
        var now = DateTimeOffset.UtcNow;
        write(memo, now);
        await db.SaveChangesAsync(cancellationToken);
        return new MemoWriteResult(true, text, now);
    }
}
