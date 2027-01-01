using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Notifications;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;
using VRCX.Testing.Live;

namespace VRCX.API.IntegrationTests.Tests;

// The notifications topic on /1/ws (docs/live-topics.md): a subscription's snapshot is the first
// page GET notifications returns with includeHidden, and every way a notification changes (the
// pipeline, the Notifications page's actions, taking one off the page) reaches it as a delta,
// numbered without gaps, for that account only.
public sealed class NotificationsTopicTests
{
    /// <summary>Longer than the coalescing window: a delta that was coming has come by then.</summary>
    private static readonly TimeSpan Quiet = NotificationsTopic.DefaultCoalesceWindow * 4;

    private static async Task<(VrcxScenario App, FakeUser Bob, FakeNotification Invite)> StartAsync()
    {
        var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.User("usr_bob", "Bob");
        var invite = app.Vrchat.Notification("invite", bob, n => n.Message("come over").Details(new JsonObject { ["worldName"] = "Lobby" }));
        await app.LoginAsync();
        return (app, bob, invite);
    }

    private static async Task<JsonElement[]> RestAsync(VrcxScenario app) =>
        (await app.GetJsonAsync(app.AccountPath("notifications?pageSize=500&includeHidden=true"))).GetProperty("items").EnumerateArray().ToArray();

    [Test, Regressions.Issue(209)]
    public async Task Issue_209_the_notifications_page_and_live_snapshot_show_the_incoming_invite()
    {
        var (app, bob, invite) = await StartAsync();
        await using var _ = app;
        await using var live = await app.ConnectLiveAsync();
        var hello = live.Received.First(m => m.MessageCase == ServerMessage.MessageOneofCase.Hello).Hello;
        await Assert.That(hello.Topics).Contains(NotificationsTopic.TopicName);

        var snapshot = await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);
        var rest = await RestAsync(app);

        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.Notifications.Notifications.Select(n => n.Id)).IsEquivalentTo(rest.Select(n => n.GetProperty("id").GetString()!), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var row = snapshot.Notifications.Notifications.Single(n => n.Id == invite.Id);
        var restRow = rest.Single(n => n.GetProperty("id").GetString() == invite.Id);
        await Assert.That(row.Type).IsEqualTo("invite");
        await Assert.That(row.Version).IsEqualTo(1);
        await Assert.That(row.SenderUserId).IsEqualTo(bob.Id);
        await Assert.That(row.SenderDisplayName).IsEqualTo(restRow.GetProperty("senderDisplayName").GetString());
        await Assert.That(row.Message).IsEqualTo("come over");
        await Assert.That(restRow.GetProperty("message").GetString()).IsEqualTo("come over");
        await Assert.That(JsonDocument.Parse(row.DetailsJson).RootElement.GetProperty("worldName").GetString()).IsEqualTo("Lobby");
        await Assert.That(row.Seen).IsFalse();
        await Assert.That(row.Hidden).IsFalse();
        await Assert.That(row.CreatedAt.ToDateTimeOffset()).IsEqualTo(restRow.GetProperty("createdAt").GetDateTimeOffset());
    }

    [Test]
    public async Task Hourly_refresh_ignores_nul_padding_and_the_page_skips_old_identical_renames()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        const string name = "\u2764\ufe0f\U0001f499";
        var club = app.Vrchat.Group("grp_hearts", name);
        app.Vrchat.Member(me.Id, club);
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        db.Notifications.Add(VRCX.Common.Services.Ingestion.VrchatStore.GroupChangeNotice(
            me.Id, "grp_hearts", name, null, $"Name changed from {name} to {name}", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        club.Set("name", name + "\0");
        foreach (var count in new[] { 12, 13 })
        {
            club.Set("memberCount", count);
            await app.Jobs.FullSyncAsync();
        }
        await Assert.That(await db.Notifications.CountAsync(n => n.Type == "groupChange")).IsEqualTo(1);
        await Assert.That((await RestAsync(app)).Where(n => n.GetProperty("type").GetString() == "groupChange")).IsEmpty();
    }

    [Test]
    public async Task Repeated_group_reads_compare_the_displayed_names_and_report_a_real_rename_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_notice", "Club\u01c3");
        app.Vrchat.Member(me.Id, club);
        await app.LoginAsync();

        // A cache written before name cleanup may still hold the raw punctuation.
        await using (var db = app.CreateDbContext())
            await db.Groups.Where(g => g.Id == "grp_notice").ExecuteUpdateAsync(s => s.SetProperty(g => g.Name, "Club\u01c3"));

        // A member count change forces a fresh group read even when its name is unchanged.
        app.Vrchat.ClearRequests();
        club.Set("memberCount", 12);
        await app.Jobs.FullSyncAsync();
        app.Vrchat.AssertCalled("GET", "groups/grp_notice");
        await Assert.That((await RestAsync(app)).Where(n => n.GetProperty("type").GetString() == "groupChange")).IsEmpty();

        club.Set("name", "New  Club\u01c3");
        await app.Jobs.FullSyncAsync();
        club.Set("memberCount", 14);
        await app.Jobs.FullSyncAsync();
        var notice = (await RestAsync(app)).Single(n => n.GetProperty("type").GetString() == "groupChange");
        await Assert.That(notice.GetProperty("message").GetString()).IsEqualTo("Name changed from Club! to New Club!");
    }

    [Test]
    public async Task Boop_details_reach_the_page_and_live_topic_without_replacing_v2_data()
    {
        var (app, bob, _) = await StartAsync();
        await using var __ = app;
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);
        var boop = app.Vrchat.NotificationV2("boop", new JsonObject
        {
            ["senderUserId"] = bob.Id,
            ["title"] = "Boop!",
            ["message"] = "original",
            ["data"] = new JsonObject { ["emojiId"] = "old", ["source"] = "game" },
            ["details"] = new JsonObject { ["emojiId"] = "default_wave", ["emojiVersion"] = "2" },
        });
        await app.Pipeline.NotificationV2Async(boop);
        var id = (string)boop["id"]!;
        var delta = await live.DeltaAsync(1);
        var entry = delta.Notifications.Upserts.Single(n => n.Id == id);
        using var details = JsonDocument.Parse(entry.DetailsJson);
        var rest = (await RestAsync(app)).Single(n => n.GetProperty("id").GetString() == id);
        await Assert.That(JsonElement.DeepEquals(rest.GetProperty("details"), details.RootElement)).IsTrue();
        await Assert.That(details.RootElement.GetProperty("emojiId").GetString()).IsEqualTo("default_wave");
        await Assert.That(details.RootElement.GetProperty("emojiVersion").GetString()).IsEqualTo("2");
        await Assert.That(details.RootElement.GetProperty("source").GetString()).IsEqualTo("game");

        // A subsequent refresh may omit details, but still carries the original data.
        boop.Remove("details");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null), "refresh");
        await using var db = app.CreateDbContext();
        var stored = await db.Notifications.SingleAsync(n => n.Id == id);
        await Assert.That(stored.Details!.RootElement.GetProperty("emojiId").GetString()).IsEqualTo("old");
        await Assert.That(stored.V2Details!.RootElement.GetProperty("emojiId").GetString()).IsEqualTo("default_wave");
        await Assert.That(stored.Message).IsEqualTo("original");
        await Assert.That(LiveEvents.Notification(stored, bob.DisplayName).Notification.Message).IsEqualTo("Boop! wave");
    }

    [Test]
    public async Task A_notification_arriving_and_being_seen_are_whole_row_deltas_numbered_one_after_another()
    {
        var (app, bob, _) = await StartAsync();
        await using var __ = app;
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        var request = app.Vrchat.Notification("requestInvite", bob, n => n.Message("can I join"));
        await app.Pipeline.NotificationAsync(request);
        var arrived = await live.DeltaAsync(1);
        await Assert.That(arrived.Rev).IsEqualTo(2ul);
        var row = arrived.Notifications.Upserts.Single();
        await Assert.That((row.Id, row.Type, row.Message, row.Seen)).IsEqualTo((request.Id, "requestInvite", "can I join", false));
        await Assert.That(arrived.Notifications.RemovedIds).IsEmpty();

        await app.Pipeline.SeeNotificationAsync(request.Id);
        var seen = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(seen.Notifications.Upserts.Single().Id).IsEqualTo(request.Id);
        await Assert.That(seen.Notifications.Upserts.Single().Seen).IsTrue();
    }

    // The nav dot lit on the `notification` server event, which only the pipeline's notifications
    // and the instance notices made from its events publish. A row a sync, the Notifications page's
    // actions or a group change notice writes reaches the topic as an upsert too, and must not light it.
    [Test]
    public async Task Only_what_the_pipeline_delivers_is_marked_received_and_every_other_write_is_not()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var bob = app.Vrchat.User("usr_bob", "Bob");
        var club = app.Vrchat.Group("grp_club", "Club");
        var guild = app.Vrchat.Group("grp_guild", "Guild");
        app.Vrchat.Member(me.Id, club);
        app.Vrchat.Member(me.Id, guild);
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        // A version 1 notification from the pipeline.
        var request = app.Vrchat.Notification("requestInvite", bob, n => n.Message("can I join"));
        await app.Pipeline.NotificationAsync(request);
        var first = await live.DeltaAsync(1);
        await Assert.That(first.Notifications.Upserts.Select(n => n.Id)).IsEquivalentTo(new[] { request.Id });
        await Assert.That(first.Notifications.ReceivedIds).IsEquivalentTo(new[] { request.Id });

        // A version 2 notification from the pipeline.
        var boop = app.Vrchat.NotificationV2("boop", new JsonObject { ["senderUserId"] = bob.Id, ["message"] = "boop" });
        await app.Pipeline.NotificationV2Async(boop);
        var second = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(second.Notifications.ReceivedIds).IsEquivalentTo(new[] { (string)boop["id"]! });

        // The instance notice the server makes of the pipeline's instance-closed.
        await app.Pipeline.InstanceClosedAsync("wrld_closed:1~region(eu)");
        var notice = await live.DeltaAsync(1, d => d.Rev == 4);
        await Assert.That(notice.Notifications.Upserts.Select(n => n.Type)).IsEquivalentTo(new[] { "instance.closed" });
        await Assert.That(notice.Notifications.ReceivedIds).IsEquivalentTo(notice.Notifications.Upserts.Select(n => n.Id));

        // The pipeline marking one seen is a change to a row, not a notification arriving.
        await app.Pipeline.SeeNotificationAsync(request.Id);
        var seen = await live.DeltaAsync(1, d => d.Rev == 5);
        await Assert.That(seen.Notifications.Upserts.Single().Seen).IsTrue();
        await Assert.That(seen.Notifications.ReceivedIds).IsEmpty();

        // A notification the notification refresh finds on VRChat: stored, not received.
        var found = app.Vrchat.Notification("invite", bob, n => n.Message("found by the refresh"));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null), "refresh");
        var refreshed = await live.DeltaAsync(1, d => d.Rev == 6);
        await Assert.That(refreshed.Notifications.Upserts.Select(n => n.Id)).Contains(found.Id);
        await Assert.That(refreshed.Notifications.ReceivedIds).IsEmpty();

        // The Notifications page's own action.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"notifications/{found.Id}/hide"), null), "decline");
        var hidden = await live.DeltaAsync(1, d => d.Rev == 7);
        await Assert.That(hidden.Notifications.Upserts.Single().Hidden).IsTrue();
        await Assert.That(hidden.Notifications.ReceivedIds).IsEmpty();

        // The group change notices of a sync.
        club.Set("name", "Club Renamed");
        app.Vrchat.LeaveGroup(me.Id, guild.Id);
        await app.SyncAsync();
        var changes = await live.DeltaAsync(1, d => d.Notifications.Upserts.Any(n => n.Type == "groupChange"));
        await Assert.That(changes.Notifications.Upserts.Count(n => n.Type == "groupChange")).IsEqualTo(2);
        await Assert.That(changes.Notifications.ReceivedIds).IsEmpty();
    }

    // A row received once is not marked received again by a later change to it.
    [Test]
    public async Task A_row_received_once_is_not_marked_received_by_a_later_change()
    {
        var (app, bob, _) = await StartAsync();
        await using var __ = app;
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        var request = app.Vrchat.Notification("requestInvite", bob);
        await app.Pipeline.NotificationAsync(request);
        var arrived = await live.DeltaAsync(1);
        await Assert.That(arrived.Notifications.ReceivedIds).IsEquivalentTo(new[] { request.Id });
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"notifications/{request.Id}/hide"), null), "decline");
        var later = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(later.Notifications.Upserts.Single().Hidden).IsTrue();
        await Assert.That(later.Notifications.ReceivedIds).IsEmpty();
    }

    [Test]
    public async Task Declining_marks_the_row_hidden_and_taking_it_off_the_page_removes_it()
    {
        var (app, _, invite) = await StartAsync();
        await using var __ = app;
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"notifications/{invite.Id}/hide"), null), "decline");
        var hidden = await live.DeltaAsync(1);
        await Assert.That(hidden.Notifications.Upserts.Single().Id).IsEqualTo(invite.Id);
        await Assert.That(hidden.Notifications.Upserts.Single().Hidden).IsTrue();

        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"notifications/{invite.Id}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var removed = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(removed.Notifications.RemovedIds).IsEquivalentTo(new[] { invite.Id });
        await Assert.That(removed.Notifications.Upserts).IsEmpty();
        await Assert.That((await RestAsync(app)).Select(n => n.GetProperty("id").GetString())).DoesNotContain(invite.Id);
    }

    [Test]
    public async Task An_answered_friend_request_leaves_the_list_as_it_leaves_rests()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.User("usr_bob", "Bob");
        var request = app.Vrchat.Notification("friendRequest", bob);
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);
        await Assert.That(snapshot.Notifications.Notifications.Select(n => n.Id)).Contains(request.Id);

        // Answered on another device: VRChat no longer lists it, and the refresh hides it in one statement.
        app.Vrchat.RemoveNotification(request.Id);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null), "refresh");

        var delta = await live.DeltaAsync(1, d => d.Notifications.RemovedIds.Contains(request.Id));
        await Assert.That(delta.Notifications.Upserts.Select(n => n.Id)).DoesNotContain(request.Id);
        await Assert.That((await RestAsync(app)).Select(n => n.GetProperty("id").GetString())).DoesNotContain(request.Id);
    }

    [Test]
    public async Task A_sender_changing_their_name_sends_the_rows_they_sent_with_the_new_name()
    {
        var (app, bob, invite) = await StartAsync();
        await using var __ = app;
        var carol = app.Vrchat.User("usr_carol", "Carol");
        var other = app.Vrchat.Notification("invite", carol);
        await app.Pipeline.NotificationAsync(other);
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);
        await Assert.That(snapshot.Notifications.Notifications.Single(n => n.Id == invite.Id).SenderDisplayName).IsEqualTo("Bob");
        await Assert.That(snapshot.Notifications.Notifications.Select(n => n.Id)).Contains(other.Id);

        await using (var db = app.CreateDbContext())
        {
            var user = await db.Users.FindAsync(bob.Id);
            user!.DisplayName = "Bobby";
            await db.SaveChangesAsync();
        }

        var renamed = await live.DeltaAsync(1);
        // Bob's row only: Carol's shows nothing new.
        await Assert.That(renamed.Notifications.Upserts.Select(n => (n.Id, n.SenderDisplayName))).IsEquivalentTo(new[] { (invite.Id, "Bobby") });
        var rest = (await RestAsync(app)).Single(n => n.GetProperty("id").GetString() == invite.Id);
        await Assert.That(rest.GetProperty("senderDisplayName").GetString()).IsEqualTo("Bobby");

        // A user who sent nothing changes their name: nothing is sent.
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_stranger", DisplayName = "Stranger" });
            await db.SaveChangesAsync();
            (await db.Users.FindAsync("usr_stranger"))!.DisplayName = "Stranger2";
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);
    }

    [Test]
    public async Task Changes_within_the_window_are_one_delta_and_a_change_nobody_can_see_is_none()
    {
        var (app, bob, invite) = await StartAsync();
        await using var __ = app;
        app.Services.GetRequiredService<NotificationsTopic>().CoalesceWindow = TimeSpan.FromSeconds(1);
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        var first = app.Vrchat.Notification("requestInvite", bob);
        var second = app.Vrchat.Notification("requestInvite", bob);
        await app.Pipeline.NotificationAsync(first);
        await app.Pipeline.NotificationAsync(second);
        await app.Pipeline.SeeNotificationAsync(first.Id);

        var delta = await live.DeltaAsync(1);
        await Assert.That(delta.Rev).IsEqualTo(2ul);
        await Assert.That(delta.Notifications.Upserts.Select(n => n.Id)).IsEquivalentTo(new[] { first.Id, second.Id });
        await Assert.That(delta.Notifications.Upserts.Single(n => n.Id == first.Id).Seen).IsTrue();

        // The same row written again with the same values: read again, found equal, not sent.
        await using (var db = app.CreateDbContext())
        {
            var row = await db.Notifications.FindAsync(app.AccountId, invite.Id);
            row!.FetchedAt = row.FetchedAt.AddSeconds(1);
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Another_accounts_notifications_do_not_reach_this_subscription_and_unsubscribing_drops_the_feed()
    {
        var (app, _, _) = await StartAsync();
        await using var __ = app;
        var topic = app.Services.GetRequiredService<NotificationsTopic>();
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);
        await Assert.That(topic.FeedCount).IsEqualTo(1);

        const string other = "usr_other_account";
        await using (var db = app.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(new User { Id = other, DisplayName = "Other" });
            db.Accounts.Add(new Account { UserId = other, LoggedInAt = now });
            db.Notifications.Add(new Notification { Id = "not_theirs", OwnerUserId = other, Type = "invite", Version = 1, CreatedAt = now, FetchedAt = now });
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);

        await live.UnsubscribeAsync(1);
        await live.PingAsync();
        await Assert.That(topic.FeedCount).IsEqualTo(0);
    }

    // The commit hooks run when SaveChanges returns, which inside an explicit transaction is before
    // the commit: the topic read the old row through its own connection, sent nothing, and was not
    // told again when the transaction committed. And a rollback had already been announced.
    [Test]
    public async Task A_change_saved_inside_a_transaction_is_announced_when_it_commits_and_not_when_it_rolls_back()
    {
        var (app, _, invite) = await StartAsync();
        await using var __ = app;
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, "notifications", app.AccountId);

        await using (var db = app.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            (await db.Notifications.SingleAsync(n => n.Id == invite.Id)).Seen = true;
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);

        await using (var db = app.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            (await db.Notifications.SingleAsync(n => n.Id == invite.Id)).Seen = true;
            await db.SaveChangesAsync();
            // Longer than the topic waits before it reads: told at the save, it would read now and find nothing changed.
            await Task.Delay(Quiet);
            await Assert.That(live.Deltas(1)).IsEmpty();
            await transaction.CommitAsync();
        }
        var seen = await live.DeltaAsync(1);
        await Assert.That(seen.Notifications.Upserts.Single().Id).IsEqualTo(invite.Id);
        await Assert.That(seen.Notifications.Upserts.Single().Seen).IsTrue();

        // A transaction left without a commit or a rollback leaves nothing behind for the next one
        // on the same pooled context to announce.
        await using (var db = app.CreateDbContext())
        {
            var transaction = await db.Database.BeginTransactionAsync();
            (await db.Notifications.SingleAsync(n => n.Id == invite.Id)).Hidden = true;
            await db.SaveChangesAsync();
            await transaction.DisposeAsync();
        }
        await using (var db = app.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await transaction.CommitAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet, d => d.Rev > seen.Rev);
    }
}
