using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notifications;

/// <summary>
/// What tells <see cref="NotificationsTopic"/> a notification changed, so no path can change one
/// without a delta. Notifications are written in many places (the pipeline, the syncs, the
/// Notifications page's actions, a boop sent back, a group change noticed by a sync); all of them
/// change tracked rows, which the <see cref="CommitHook"/> sees and announces once they commit. The
/// two changes made in bulk, which no change tracker sees, are made here. The hook also sees a
/// user's display name change, since a row shows its sender's name.
/// </summary>
public sealed class NotificationWriter(NotificationsTopic topic)
{
    /// <summary>What the pipeline delivered in each unit of work, until its save announces it.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<VrcxContext, HashSet<(string AccountId, string Id)>> _received = new();

    /// <summary>
    /// The pipeline delivered this notification (or the server made an instance notice of its
    /// event): once the unit of work commits, the topic's delta that sends the row says it was
    /// received, which is what lights the Notifications nav dot. It is the one fact a row does not
    /// show: the same row written by a sync, the Notifications page's actions or a group change
    /// notice is sent without it, as the `notification` event was never published for those.
    /// </summary>
    public void Received(VrcxContext db, Notification row) =>
        _received.GetOrCreateValue(db).Add((row.OwnerUserId, row.Id));

    /// <summary>
    /// A friend request VRChat no longer lists was answered somewhere: the original drops those on
    /// refresh. Hides every open friend request of the account that is not in <paramref name="listed"/>.
    /// </summary>
    public async Task HideAnsweredRequestsAsync(VrcxContext db, string accountId, IReadOnlyCollection<string> listed, CancellationToken ct)
    {
        var hidden = await db.Notifications
            .Where(n => n.OwnerUserId == accountId && (n.Type == "friendRequest" || n.Type == "ignoredFriendRequest") && !n.Hidden && !listed.Contains(n.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Hidden, true), ct);
        // Which ones is not known from the count, so the topic reads its rows again.
        if (hidden > 0) topic.Changed(accountId, null);
    }

    /// <summary>Takes a notification off the page. The row stays in the database. False when there is no such notification.</summary>
    public async Task<bool> RemoveFromLogAsync(VrcxContext db, string accountId, string notificationId, CancellationToken ct)
    {
        var updated = await db.Notifications.Where(n => n.OwnerUserId == accountId && n.Id == notificationId)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.LogHidden, true), ct);
        if (updated > 0) topic.Changed(accountId, [notificationId]);
        return updated > 0;
    }

    /// <summary>
    /// Notifications were written without a change tracker (the import of an original VRCX
    /// database): every subscribed account's rows are read again.
    /// </summary>
    public void HistoryImported() => topic.AllChanged();

    /// <summary>What one unit of work changes that a notification row shows, read before its save, as the announcement of it; null when nothing.</summary>
    private Action? Collect(VrcxContext db)
    {
        List<(string AccountId, string Id)> changed = [];
        List<(string AccountId, string Id)> received = [];
        var delivered = _received.TryGetValue(db, out var set) ? set : null;
        foreach (var entry in db.ChangeTracker.Entries<Notification>())
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                var key = (entry.Entity.OwnerUserId, entry.Entity.Id);
                changed.Add(key);
                if (delivered?.Remove(key) == true) received.Add(key);
            }
        List<string> renamed = [];
        foreach (var entry in db.ChangeTracker.Entries<User>())
            if (entry.State == EntityState.Modified && entry.Property(nameof(User.DisplayName)).IsModified)
                renamed.Add(entry.Entity.Id);
        if (changed.Count == 0 && renamed.Count == 0) return null;
        return () =>
        {
            // Before the changes that send them.
            foreach (var account in received.GroupBy(c => c.AccountId))
                topic.Received(account.Key, account.Select(c => c.Id).Distinct().ToList());
            foreach (var account in changed.GroupBy(c => c.AccountId))
                topic.Changed(account.Key, account.Select(c => c.Id).Distinct().ToList());
            topic.SendersChanged(renamed);
        };
    }

    /// <summary>
    /// The writer's commit step: reads which notifications a SaveChanges is about to write and
    /// announces them once it committed (inside an explicit transaction, once that commits:
    /// <see cref="AfterCommit"/>). Resolved lazily: the writer needs the context factory this hook is part of.
    /// </summary>
    public sealed class CommitHook(Lazy<NotificationWriter> writer, AfterCommit afterCommit) : CommitAnnouncer(afterCommit)
    {
        protected override Action? Collect(VrcxContext db) => writer.Value.Collect(db);
    }
}
