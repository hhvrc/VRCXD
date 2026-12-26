using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Automation;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VrchatNotification = VRCX.Vrchat.Models.Notification;

namespace VRCX.API.IntegrationTests.Tests;

// The original's auto-decline: with the setting on, a friend request from someone never seen in an
// instance (no game log join by id or name) is hidden; someone met in game is left alone.
public sealed class AutoDeclineTests
{
    [Test]
    public async Task Brief_visit_filter_counts_only_the_time_together_and_keeps_current_players()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var automation = app.Services.GetRequiredService<AccountAutomation>();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var db = app.CreateDbContext())
        {
            const string room = "wrld_brief:1";
            db.Worlds.Add(new World { Id = "wrld_brief", Name = "Room" });
            db.Instances.Add(new Instance { Location = room, WorldId = "wrld_brief", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public });
            void Stay(string id, int join, int? leave)
            {
                if (id != app.AccountId) db.Users.Add(new User { Id = id, DisplayName = id });
                db.InstanceVisits.Add(new InstanceVisit { UserId = id, InstanceLocation = room, JoinedAt = at.AddSeconds(join),
                    LeftAt = leave is int end ? at.AddSeconds(end) : null, Source = VisitSource.GameLog });
            }
            Stay(app.AccountId!, 100, null);
            Stay("usr_brief", 0, 159);
            Stay("usr_minute", 0, 160);
            Stay("usr_two", 0, 220);
            Stay("usr_here", 3599, null);
            await db.SaveChangesAsync();
        }

        Task<bool> Decline(string who) => automation.DeclineFriendRequestAsync(app.AccountId!,
            new VrchatNotification { Id = "not_" + who, Type = "friendRequest", SenderUserId = "usr_" + who }, CancellationToken.None);
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoDeclineFriendRequests = true });
        await Assert.That(await Decline("brief")).IsFalse();
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoDeclineFriendRequests = true, autoDeclineBriefVisits = true });
        await Assert.That(await Decline("here")).IsFalse();
        await Assert.That(await Decline("minute")).IsFalse();
        app.Vrchat.Json("auth/user/notifications/not_brief/hide", """{"id":"not_brief"}""");
        await Assert.That(await Decline("brief")).IsTrue();
        app.Vrchat.AssertCalled("PUT", "auth/user/notifications/not_brief/hide");

        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoDeclineFriendRequests = true, autoDeclineBriefVisits = true, autoDeclineVisitMinutes = 2 });
        await Assert.That(await Decline("two")).IsFalse();
        app.Vrchat.Json("auth/user/notifications/not_minute/hide", """{"id":"not_minute"}""");
        await Assert.That(await Decline("minute")).IsTrue();
        app.Vrchat.AssertCalled("PUT", "auth/user/notifications/not_minute/hide");

        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoDeclineFriendRequests = true, autoDeclineOutsideInstance = true });
        await Assert.That(await Decline("here")).IsFalse();
        app.Vrchat.AssertNotCalled("PUT", "auth/user/notifications/not_here/hide");
        app.Vrchat.Json("auth/user/notifications/not_two/hide", """{"id":"not_two"}""");
        await Assert.That(await Decline("two")).IsTrue();
        app.Vrchat.AssertCalled("PUT", "auth/user/notifications/not_two/hide");

        await using var ended = app.CreateDbContext();
        ended.InstanceVisits.Single(v => v.UserId == app.AccountId && v.InstanceLocation == "wrld_brief:1").LeftAt = at.AddSeconds(3600);
        await ended.SaveChangesAsync();
        await Assert.That(await Decline("minute")).IsFalse();
    }

    // Spam accounts nobody had met filled the notifications with friend requests.
    [Test, Regressions.Pr(1867)]
    public async Task Pr_1867_friend_requests_from_strangers_are_declined_and_from_people_met_are_kept()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-decline");
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me"),
            GameLog.Location("wrld_decline:1~region(eu)", "Decline"),
            GameLog.PlayerJoined("Met Before", "usr_met"));
        app.Vrchat
            .Json("auth/user/notifications/not_stranger/hide", """{"id":"not_stranger"}""")
            .Json("auth/user/notifications/not_met/hide", """{"id":"not_met"}""");
        var automation = app.Services.GetRequiredService<AccountAutomation>();
        var stranger = new VrchatNotification { Id = "not_stranger", Type = "friendRequest", SenderUserId = "usr_stranger", SenderUsername = "Stranger" };
        var met = new VrchatNotification { Id = "not_met", Type = "friendRequest", SenderUserId = "usr_met", SenderUsername = "Met Before" };
        var metByName = new VrchatNotification { Id = "not_met", Type = "friendRequest", SenderUserId = "usr_other_id", SenderUsername = "Met Before" };

        // Someone met only by another account on this server is still a stranger to this one.
        await using (var db = app.CreateDbContext())
        {
            if (!db.Users.Any(u => u.Id == "usr_stranger")) db.Users.Add(new VRCX.Common.VrcxDb.User { Id = "usr_stranger", DisplayName = "Stranger" });
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = "wrld_elsewhere", Name = "Elsewhere" });
            db.Instances.Add(new VRCX.Common.VrcxDb.Instance { Location = "wrld_elsewhere:9", WorldId = "wrld_elsewhere", InstanceId = "9", InstanceName = "9", Type = VRCX.Common.VrcxDb.InstanceAccessType.Public });
            db.InstanceVisits.Add(new VRCX.Common.VrcxDb.InstanceVisit { UserId = "usr_stranger", InstanceLocation = "wrld_elsewhere:9", JoinedAt = DateTimeOffset.UtcNow, Source = VRCX.Common.VrcxDb.VisitSource.GameLog });
            await db.SaveChangesAsync();
        }

        // Off by default.
        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, stranger, CancellationToken.None)).IsFalse();

        await app.Api.PutAsJsonAsync($"/1/accounts/{app.AccountId}/settings", new { autoDeclineFriendRequests = true });
        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, met, CancellationToken.None)).IsFalse();
        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, metByName, CancellationToken.None)).IsFalse();
        app.Vrchat.AssertNotCalled("PUT", "auth/user/notifications/not_met/hide");

        var invite = new VrchatNotification { Id = "not_invite", Type = "invite", SenderUserId = "usr_stranger", SenderUsername = "Stranger" };
        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, invite, CancellationToken.None)).IsFalse();
        app.Vrchat.AssertNotCalled("PUT", "auth/user/notifications/not_invite/hide");

        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, stranger, CancellationToken.None)).IsTrue();
        app.Vrchat.AssertCalled("PUT", "auth/user/notifications/not_stranger/hide");
    }
}
