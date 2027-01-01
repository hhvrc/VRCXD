using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.GameLog;

/// <summary>
/// What tells <see cref="GameLogTopic"/> a game log row changed, so no path can change one without
/// a delta. The rows are written by the game log ingest (the agent's batches, the game stopping, the
/// IPC packets), and hidden by the Game Log page through <see cref="GameLogActions"/>; all of them
/// change tracked rows, which the <see cref="CommitHook"/> sees and announces once they commit. The
/// one bulk write, the import of a VRCX database, announces through <see cref="HistoryImported"/>.
/// </summary>
public sealed class GameLogWriter(GameLogTopic topic)
{
    /// <summary>
    /// Game log rows were written without a change tracker (the import of an original VRCX
    /// database): every subscribed account's rows are read again.
    /// </summary>
    public void HistoryImported() => topic.AllChanged();

    /// <summary>What one unit of work changes that a game log row shows, read before its save, as the announcement of it; null when nothing.</summary>
    private Action? Collect(VrcxContext db)
    {
        // The rows' ids are the database's, given by the save: the keys are made once it ran.
        List<Func<IEnumerable<string>>> rows = [];
        List<(string AccountId, string Key)> hidden = [];
        HashSet<string> users = [with(StringComparer.Ordinal)];
        HashSet<string> worlds = [with(StringComparer.Ordinal)];
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            switch (entry.Entity)
            {
                // A stay is the account's own Location row, or someone else's joined and left rows.
                case InstanceVisit v when v.Source == VisitSource.GameLog:
                    rows.Add(() => [$"Location:{v.Id}", $"OnPlayerJoined:{v.Id}", $"OnPlayerLeft:{v.Id}"]);
                    break;
                case VideoPlay p:
                    rows.Add(() => [$"VideoPlay:{p.Id}"]);
                    break;
                case PortalSpawn p:
                    rows.Add(() => [$"PortalSpawn:{p.Id}"]);
                    break;
                case GameLogEvent e:
                    rows.Add(() => [$"{e.Kind}:{e.Id}"]);
                    break;
                case ResourceLoad r:
                    rows.Add(() => [$"{(r.Kind == "image" ? "ImageLoad" : "StringLoad")}:{r.Id}"]);
                    break;
                case GameLogHiddenEntry h:
                    hidden.Add((h.OwnerUserId, h.EntryKey));
                    break;
                case User u when entry.State == EntityState.Modified && entry.Property(nameof(User.DisplayName)).IsModified:
                    users.Add(u.Id);
                    break;
                case World w when entry.State == EntityState.Modified && entry.Property(nameof(World.Name)).IsModified:
                    worlds.Add(w.Id);
                    break;
                case Friendship f when entry.State != EntityState.Modified || entry.Property(nameof(Friendship.EndedAt)).IsModified:
                    users.Add(f.FriendUserId);
                    break;
                case Favorite f when f.Type == FavoriteType.Friend:
                    users.Add(f.TargetId);
                    break;
                case LocalFavorite f when f.Type == FavoriteType.Friend:
                    users.Add(f.TargetId);
                    break;
            }
        }
        if (rows.Count == 0 && hidden.Count == 0 && users.Count == 0 && worlds.Count == 0) return null;
        return () =>
        {
            if (rows.Count > 0) topic.RowsChanged(rows.SelectMany(keys => keys()).ToHashSet(StringComparer.Ordinal));
            foreach (var account in hidden.GroupBy(h => h.AccountId))
                topic.Changed(account.Key, account.Select(h => h.Key).Distinct(StringComparer.Ordinal).ToList());
            topic.UsersChanged(users);
            topic.WorldsChanged(worlds);
        };
    }

    /// <summary>
    /// The writer's commit step: reads which game log rows a SaveChanges is about to write and
    /// announces them once it committed (inside an explicit transaction, once that commits:
    /// <see cref="AfterCommit"/>). Resolved lazily: the writer needs the context factory this hook is part of.
    /// </summary>
    public sealed class CommitHook(Lazy<GameLogWriter> writer, AfterCommit afterCommit) : CommitAnnouncer(afterCommit)
    {
        protected override Action? Collect(VrcxContext db) => writer.Value.Collect(db);
    }
}
