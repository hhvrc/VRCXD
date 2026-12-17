using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Friends;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class FriendLogTopicTests
{
    private const string Topic = FriendLogTopic.TopicName;
    private const string UserId = "usr_log_friend";
    private static readonly TimeSpan Quiet = FriendLogTopic.DefaultCoalesceWindow * 4;

    [Test, Regressions.Issue(13)]
    public async Task Issue_13_the_snapshot_matches_rest_and_a_baseline_friends_first_changes_arrive_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend(UserId, "Before");
        app.Vrchat.Friend("usr_log_other", "Other");
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        var now = app.Time.GetUtcNow().AddMinutes(1);
        await FriendWriter.LogRequestAsync(db, app.AccountId!, "usr_log_request", "FriendRequest", now, default);
        var rest = await app.GetJsonAsync(app.AccountPath("friend-log"));
        app.Vrchat.ClearRequests();
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        var history = snapshot.FriendLog.Histories.Single();
        var entry = history.Rows.Single();
        await Assert.That(rest.GetArrayLength()).IsEqualTo(1);
        await Assert.That(history.UserId).IsEqualTo(rest[0].GetProperty("userId").GetString());
        await Assert.That(entry.Key).IsEqualTo(rest[0].GetProperty("key").GetString());
        await Assert.That(entry.DisplayName).IsEqualTo(rest[0].GetProperty("displayName").GetString());
        await Assert.That(entry.CreatedAt.ToDateTimeOffset()).IsEqualTo(rest[0].GetProperty("createdAt").GetDateTimeOffset());
        await Assert.That(entry.HasFriendNumber).IsFalse();

        db.UserDisplayNameChanges.Add(new UserDisplayNameChange { UserId = UserId, ChangedAt = now, PreviousDisplayName = "Before", DisplayName = "After" });
        db.UserTrustChanges.Add(new UserTrustChange { UserId = UserId, ChangedAt = now.AddSeconds(1), PreviousTrustLevel = "Visitor", TrustLevel = "User" });
        await db.SaveChangesAsync();
        var delta = await live.DeltaAsync(1);
        await Assert.That(delta.Rev).IsEqualTo(snapshot.Rev + 1);
        var changed = delta.FriendLog.Upserts.Single();
        await Assert.That(changed.UserId).IsEqualTo(UserId);
        await Assert.That(changed.Rows.Select(r => r.Type).ToArray()).IsEquivalentTo(new[] { "TrustLevel", "DisplayName" });
        await Assert.That(changed.Rows[0].TrustLevel).IsEqualTo("User");
        await Assert.That(changed.Rows[0].PreviousTrustLevel).IsEqualTo("Visitor");
        await Assert.That(changed.Rows[1].PreviousDisplayName).IsEqualTo("Before");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task Requests_cancellations_and_hides_reach_only_the_owning_account_after_commit()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        const string other = "usr_log_second";
        db.Users.Add(new User { Id = other, DisplayName = "Second" });
        db.Accounts.Add(new Account { UserId = other });
        await db.SaveChangesAsync();
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await live.SubscribeSnapshotAsync(2, Topic, other);
        var now = app.Time.GetUtcNow();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await FriendWriter.LogRequestAsync(db, app.AccountId!, UserId, "FriendRequest", now, default);
            await FriendWriter.LogRequestAsync(db, app.AccountId!, UserId, "CancelFriendRequest", now.AddSeconds(1), default);
            await live.AssertNoDeltaAsync(1, Quiet);
            await tx.CommitAsync();
        }
        var rows = (await live.DeltaAsync(1)).FriendLog.Upserts.Single().Rows;
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows[0].Type).IsEqualTo("CancelFriendRequest");
        await FriendWriter.HideLogEntryAsync(db, app.AccountId!, rows[0].Key, now, default);
        await Assert.That((await live.DeltaAsync(1)).FriendLog.Upserts.Single().Rows.Single().Key).IsEqualTo(rows[1].Key);
        await FriendWriter.HideLogEntryAsync(db, app.AccountId!, rows[1].Key, now, default);
        await Assert.That((await live.DeltaAsync(1)).FriendLog.RemovedUserIds.Single()).IsEqualTo(UserId);
        await live.AssertNoDeltaAsync(2, Quiet);
    }

    [Test]
    public async Task A_friendship_ending_and_imported_history_reach_the_log_and_reconnect_starts_fresh()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var friend = app.Vrchat.User(UserId, "Friend");
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await app.Pipeline.FriendAddAsync(friend);
        var added = (await live.DeltaAsync(1)).FriendLog.Upserts.Single().Rows.Single();
        await Assert.That(added.Type).IsEqualTo("Friend");
        await Assert.That(added.HasFriendNumber).IsTrue();
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await app.Pipeline.FriendDeleteAsync(friend);
        await Assert.That((await live.DeltaAsync(1)).FriendLog.Upserts.Single().Rows[0].Type).IsEqualTo("Unfriend");

        await using var db = app.CreateDbContext();
        await db.Users.Where(u => u.Id == UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "Imported"));
        app.Services.GetRequiredService<FriendWriter>().HistoryImported();
        await Assert.That((await live.DeltaAsync(1)).FriendLog.Upserts.Single().Rows[0].DisplayName).IsEqualTo("Imported");
        await live.UnsubscribeAsync(1);
        await FriendWriter.HideLogEntryAsync(db, app.AccountId!, added.Key, app.Time.GetUtcNow(), default);
        await live.AssertNoDeltaAsync(1, Quiet);
        await using var next = await app.ConnectLiveAsync();
        var snapshot = await next.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.FriendLog.Histories.Single().Rows.Single().Type).IsEqualTo("Unfriend");
    }

    [Test]
    public async Task Overflow_closes_the_subscription_instead_of_losing_updates()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        app.Services.GetRequiredService<TopicHub>().MaxQueued = 0;
        await live.SubscribeAsync(1, Topic, app.AccountId);
        await Assert.That((await live.ClosedAsync(1)).Reason).IsEqualTo(TopicCloseReason.Overflow);
    }
}
