using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.GameLog;

/// <summary>
/// What tells <see cref="CurrentInstanceTopic"/> that an account's instance or someone in it
/// changed, so no path can change what the Player List shows without a delta. The stays are opened
/// and closed in several places (the agent's game-log batches and the game stopping in
/// GameLogIngestor, the account's own location from VRChat when no PC game runs in
/// PipelineIngestor, the stays VRChat's presence opens for friends), and a row also shows the
/// player's profile, their platform from Redis, the memo and note on them, the account's
/// moderations of them and whether they are a friend. All of those change tracked rows, which the
/// <see cref="CommitHook"/> sees and announces once they commit, with the presence the unit of
/// work changed. The changes made in bulk, which no change tracker sees, are made by the methods
/// here, so the statement and its announcement cannot be separated.
/// </summary>
public sealed class CurrentInstanceWriter(
    CurrentInstanceTopic topic, VRCX.Common.Features.StatusAutomation.StatusAutomationRunner statusRules,
    VRCX.Common.Features.Notifications.Routing.NotificationRouter? notifications = null)
{
    /// <summary>
    /// The topic's subscribers, and the status rules: who shares the account's instance is what
    /// their conditions ask about, so the same changes are their reason to look again.
    /// </summary>
    private void Announce(CurrentInstanceChanges changes)
    {
        topic.Changed(changes);
        statusRules.Changed(changes);
        // A friend setting off somewhere is a presence change with no event of its own.
        if (changes.Users.Count > 0) notifications?.PresenceChanged(changes.Users);
    }

    /// <summary>
    /// Removes the account's moderations of one kind, of one user or of everyone, and announces it.
    /// One statement, which no change tracker sees, so it is made here: the Player List shows the marks.
    /// </summary>
    public async Task DeleteModerationsAsync(VrcxContext db, string accountId, string type, string? userId, CancellationToken ct)
    {
        await db.PlayerModerations
            .Where(m => m.OwnerUserId == accountId && m.Type == type && (userId == null || m.TargetUserId == userId))
            .ExecuteDeleteAsync(ct);
        AccountChanged(accountId);
    }

    /// <summary>
    /// Stores the account's home world and announces it. One statement, which no change tracker
    /// sees, so it is made here: the Player List marks the home world.
    /// </summary>
    public async Task SetHomeAsync(VrcxContext db, string accountId, string worldId, CancellationToken ct)
    {
        await db.Accounts.Where(a => a.UserId == accountId)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.HomeLocation, worldId), ct);
        AccountChanged(accountId);
    }

    private void AccountChanged(string accountId)
    {
        var changes = new CurrentInstanceChanges();
        changes.Accounts.Add(accountId);
        Announce(changes);
    }

    /// <summary>
    /// A PC of the account said the game started or stopped, or went away. Nothing is written, but
    /// while the game runs its log's stay is where the account is (CurrentLocations), so the
    /// account's list may now show another instance, and the status rules ask whether it runs.
    /// </summary>
    public void GameStateChanged(string? accountId)
    {
        if (string.IsNullOrEmpty(accountId)) return;
        AccountChanged(accountId);
        // Changed only asks accounts with a live session; the game state is asked about for any.
        statusRules.Request(accountId);
    }

    /// <summary>
    /// The presence of these users was put right in Redis from the log, outside any unit of work
    /// (RedisPresenceCache.ReconcileAsync, when Redis comes back): a row shows the player's
    /// platform, and the account's own presence is where it is when no game log says so.
    /// </summary>
    public void PresenceReconciled(IReadOnlyCollection<string> userIds)
    {
        if (userIds.Count == 0) return;
        var changes = new CurrentInstanceChanges();
        changes.Users.UnionWith(userIds);
        Announce(changes);
    }

    // The user dialog and the group reads store memberships in bulk, outside the change tracker.
    public void MembershipsChanged(params IEnumerable<string> userIds)
    {
        var changes = new CurrentInstanceChanges();
        changes.Memberships.UnionWith(userIds);
        topic.Changed(changes);
    }

    /// <summary>
    /// Stays were written without a change tracker (the import of an original VRCX database, which
    /// can close an open stay or bring one): every subscribed account's list is read again.
    /// </summary>
    public void HistoryImported() => Announce(new CurrentInstanceChanges { Everything = true });

    /// <summary>The user columns a player row shows (GameLogQueries.PlayerListAsync): a change to only others is not announced.</summary>
    private static readonly HashSet<string> ListedColumns =
    [
        nameof(User.DisplayName), nameof(User.TrustLevel), nameof(User.Tags), nameof(User.DeveloperType), nameof(User.Status),
        nameof(User.StatusDescription), nameof(User.IconUrl), nameof(User.CurrentAvatarThumbnailImageUrl), nameof(User.CurrentAvatarImageUrl),
        nameof(User.BioLinks), nameof(User.LastPlatform), nameof(User.AgeVerificationStatus),
    ];

    /// <summary>What one unit of work changes that the Player List shows, read before its save, as the announcement of it; null when nothing.</summary>
    private Action? Collect(VrcxContext db)
    {
        var changes = new CurrentInstanceChanges();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            switch (entry.Entity)
            {
                case InstanceVisit v:
                    // Whoever is in that instance sees them come or go; their own stay is where the account is.
                    changes.Locations.Add(v.InstanceLocation);
                    changes.Accounts.Add(v.UserId);
                    break;
                case Instance i when entry.State == EntityState.Added:
                    // The instance's record is what leads to its world's.
                    changes.Locations.Add(i.Location);
                    break;
                case World w when entry.State == EntityState.Added || entry.Properties.Any(p => p.IsModified && !p.Metadata.Name.EndsWith("FetchedAt", StringComparison.Ordinal)):
                    changes.Worlds.Add(w.Id);
                    break;
                case User u when entry.State == EntityState.Modified && entry.Properties.Any(p => p.IsModified && ListedColumns.Contains(p.Metadata.Name)):
                    changes.Users.Add(u.Id);
                    break;
                case GroupMember member when entry.State != EntityState.Modified ||
                    entry.Properties.Any(p => p.IsModified && p.Metadata.Name is nameof(GroupMember.LeftAt) or nameof(GroupMember.MembershipStatus) or nameof(GroupMember.Visibility)):
                    changes.Memberships.Add(member.UserId);
                    break;
                case Group group when entry.State == EntityState.Modified && entry.Property(nameof(Group.Name)).IsModified:
                    changes.Groups.Add(group.Id);
                    break;
                case UserMemo m:
                    changes.Users.Add(m.UserId);
                    break;
                case UserNote n:
                    changes.Kept.Add((n.OwnerUserId, n.TargetUserId));
                    break;
                case PlayerModeration m:
                    changes.Kept.Add((m.OwnerUserId, m.TargetUserId));
                    break;
                case Friendship f when entry.State != EntityState.Modified || entry.Property(nameof(Friendship.EndedAt)).IsModified:
                    changes.Kept.Add((f.OwnerUserId, f.FriendUserId));
                    break;
                case Account a when entry.State == EntityState.Modified && entry.Property(nameof(Account.HomeLocation)).IsModified:
                    changes.Accounts.Add(a.UserId);
                    break;
            }
        }
        // A player's platform, and where the account itself is when no game log says so.
        changes.Users.UnionWith(db.Presence.ChangedUserIds);
        changes.PresenceLocations.UnionWith(db.Presence.ChangedInstanceLocations);
        return changes.IsEmpty ? null : () => Announce(changes);
    }

    /// <summary>
    /// The writer's commit step: reads what a SaveChanges is about to write and announces it once it
    /// committed (registered after PresenceFlushInterceptor, so Redis has the presence by then). Inside
    /// an explicit transaction that is when the transaction commits, not the save (<see cref="AfterCommit"/>).
    /// Resolved lazily: the writer needs the context factory this hook is part of.
    /// </summary>
    public sealed class CommitHook(Lazy<CurrentInstanceWriter> writer, AfterCommit afterCommit) : CommitAnnouncer(afterCommit)
    {
        protected override Action? Collect(VrcxContext db) => writer.Value.Collect(db);
    }
}
