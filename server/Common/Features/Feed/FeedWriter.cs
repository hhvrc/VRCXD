using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Feed;

/// <summary>
/// What tells <see cref="FeedTopic"/> a feed row changed, so no path can change one without a delta.
/// The rows are written by the ingest (presence events and the status, bio and avatar changes, all
/// through <c>VrchatStore</c>), and what a row shows (a user's, world's or group's name, who is a
/// friend or a favorite) changes with tracked rows too; the <see cref="CommitHook"/> sees all of
/// them and announces once they commit. The bulk writes announce through
/// <see cref="AvatarRowsPurged"/>, <see cref="FavoritesChanged"/> and <see cref="HistoryImported"/>.
/// </summary>
public sealed class FeedWriter(FeedTopic topic)
{
    /// <summary>
    /// Feed rows were written without a change tracker (the import of an original VRCX database):
    /// every subscribed account's rows are read again.
    /// </summary>
    public void HistoryImported() => topic.AllChanged();

    /// <summary>
    /// <see cref="AvatarFeedCleanup"/> deleted this account's avatar rows in bulk: it reads its rows
    /// again, and the rows that are gone are removed. The purge keeps the rows of friends another
    /// account has, so no other account's feed changed.
    /// </summary>
    public void AvatarRowsPurged(string accountId) => topic.Changed(accountId, null);

    /// <summary>The account's favorite friends changed without a change tracker (a bulk delete of local favorites): rows show who is one.</summary>
    public void FavoritesChanged(string accountId) => topic.Changed(accountId, null);

    /// <summary>What one unit of work changes that a feed row shows, read before its save, as the announcement of it; null when nothing.</summary>
    private Action? Collect(VrcxContext db)
    {
        // The rows' ids are the database's, given by the save: the keys are made once it ran.
        List<Func<IEnumerable<string>>> rows = [];
        HashSet<string> users = [with(StringComparer.Ordinal)];
        HashSet<string> worlds = [with(StringComparer.Ordinal)];
        HashSet<string> groups = [with(StringComparer.Ordinal)];
        HashSet<string> locations = [with(StringComparer.Ordinal)];
        // Accounts whose friends or favorites changed: their rows are read again, which brings in
        // the stored rows of a new friend and flags who is a favorite.
        HashSet<string> accounts = [with(StringComparer.Ordinal)];
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            switch (entry.Entity)
            {
                // Whether a presence event is a GPS, Online or Offline row, or none, is the query's to say.
                case PresenceEvent e:
                    rows.Add(() => [$"GPS:{e.Id}", $"Online:{e.Id}", $"Offline:{e.Id}"]);
                    break;
                case UserStatusChange c:
                    rows.Add(() => [$"Status:{c.Id}"]);
                    break;
                case UserBioChange c:
                    rows.Add(() => [$"Bio:{c.Id}"]);
                    break;
                case UserAvatarChange c:
                    rows.Add(() => [$"Avatar:{c.Id}"]);
                    break;
                case User u when entry.State == EntityState.Modified && entry.Property(nameof(User.DisplayName)).IsModified:
                    users.Add(u.Id);
                    break;
                case World w when entry.State == EntityState.Modified && entry.Property(nameof(World.Name)).IsModified:
                    worlds.Add(w.Id);
                    break;
                case Group g when entry.State == EntityState.Modified && entry.Property(nameof(Group.Name)).IsModified:
                    groups.Add(g.Id);
                    break;
                case Instance i when entry.State == EntityState.Modified && entry.Property(nameof(Instance.GroupId)).IsModified:
                    locations.Add(i.Location);
                    break;
                case Friendship f when entry.State != EntityState.Modified || entry.Property(nameof(Friendship.EndedAt)).IsModified:
                    accounts.Add(f.OwnerUserId);
                    break;
                case Favorite f when f.Type == FavoriteType.Friend:
                    accounts.Add(f.OwnerUserId);
                    break;
                case LocalFavorite f when f.Type == FavoriteType.Friend:
                    accounts.Add(f.OwnerUserId);
                    break;
                // The Favorite Friends Groups setting decides who counts as a favorite.
                case Account a when entry.State == EntityState.Modified && entry.Property(nameof(Account.Settings)).IsModified
                                    && (entry.Property(nameof(Account.Settings)).OriginalValue as AccountSettings)?.FavoriteFriendGroups.SequenceEqual(a.Settings.FavoriteFriendGroups) != true:
                    accounts.Add(a.UserId);
                    break;
            }
        }
        if (rows.Count == 0 && users.Count == 0 && worlds.Count == 0 && groups.Count == 0 && locations.Count == 0 && accounts.Count == 0) return null;
        return () =>
        {
            if (rows.Count > 0) topic.RowsChanged(rows.SelectMany(keys => keys()).ToHashSet(StringComparer.Ordinal));
            topic.UsersChanged(users);
            topic.WorldsChanged(worlds);
            topic.GroupsChanged(groups);
            topic.LocationsChanged(locations);
            foreach (var account in accounts) topic.Changed(account, null);
        };
    }

    /// <summary>
    /// The writer's commit step: reads which feed rows a SaveChanges is about to write and announces
    /// them once it committed (inside an explicit transaction, once that commits:
    /// <see cref="AfterCommit"/>). Resolved lazily: the writer needs the context factory this hook is part of.
    /// </summary>
    public sealed class CommitHook(Lazy<FeedWriter> writer, AfterCommit afterCommit) : CommitAnnouncer(afterCommit)
    {
        protected override Action? Collect(VrcxContext db) => writer.Value.Collect(db);
    }
}
