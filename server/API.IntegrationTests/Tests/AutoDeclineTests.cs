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
    [Arguments(false)]
    [Arguments(true)]
    public async Task Brief_visit_filter_counts_only_the_time_together_and_keeps_current_players(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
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

    // Upstream #1984: the filters on the sender hide requests the encounter rules keep, and only on
    // what is known about the sender.
    [Test]
    public async Task Sender_filters_decline_on_stored_details_and_never_on_missing_ones()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var automation = app.Services.GetRequiredService<AccountAutomation>();
        var now = app.Time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using (var db = app.CreateDbContext())
        {
            const string room = "wrld_filter:1";
            db.Worlds.Add(new World { Id = "wrld_filter", Name = "Room" });
            db.Instances.Add(new Instance { Location = room, WorldId = "wrld_filter", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public });
            void Stay(string id) => db.InstanceVisits.Add(new InstanceVisit { UserId = id, InstanceLocation = room, JoinedAt = now.AddHours(-2), LeftAt = now.AddHours(-1), Source = VisitSource.GameLog });
            void Met(string who, Action<User> known)
            {
                var user = new User { Id = "usr_" + who, DisplayName = who, FirstSeenAt = now, UpdatedAt = now };
                known(user);
                db.Users.Add(user);
                Stay(user.Id);
            }
            Stay(app.AccountId!);
            Met("young", u => u.DateJoined = today.AddDays(-28));
            Met("aged", u => u.DateJoined = today.AddDays(-31));
            Met("stub", u => u.IsStub = true);
            Met("partial", _ => { });
            // Read whole once, then stored again from an object that carried no tags.
            Met("overwritten", u => u.LastFullFetchAt = now.AddDays(-1));
            Met("visitor", u => u.LastFullFetchAt = now);
            Met("tagged", u => u.Tags = ["language_eng"]);
            Met("newuser", u => { u.Tags = ["system_trust_basic"]; u.TrustLevel = "New User"; });
            Met("user", u => { u.Tags = ["system_trust_basic", "system_trust_known"]; u.TrustLevel = "User"; });
            Met("bio", u => u.Bio = "Get \uD835\uDC05ree Ｎitro \U0001D7CF now");
            Met("pronouns", u => u.Pronouns = "crypto\u2044coins");
            Met("clean", u => { u.Bio = "I like worlds"; u.Pronouns = "they/them"; });
            await db.SaveChangesAsync();
        }
        string[] everyone = ["young", "aged", "stub", "partial", "overwritten", "visitor", "tagged", "newuser", "user", "bio", "pronouns", "clean"];
        foreach (var who in everyone) app.Vrchat.Json($"auth/user/notifications/not_{who}/hide", $$"""{"id":"not_{{who}}"}""");
        Task<HttpResponseMessage> Save(object settings) => app.Api.PutAsJsonAsync(app.AccountPath("settings"), settings);
        async Task<string> Declined()
        {
            var declined = new List<string>();
            foreach (var who in everyone)
                if (await automation.DeclineFriendRequestAsync(app.AccountId!, new VrchatNotification { Id = "not_" + who, Type = "friendRequest", SenderUserId = "usr_" + who, SenderUsername = who }, CancellationToken.None))
                    declined.Add(who);
            return string.Join(",", declined);
        }

        // Off by default, and nothing on their own without the main setting.
        await Save(new { autoDeclineFriendRequests = true });
        await Assert.That(await Declined()).IsEqualTo("");
        await Save(new { autoDeclineMinAccountAgeDays = 30, autoDeclineMinTrustLevel = "User", autoDeclineKeywords = new[] { "nitro" } });
        await Assert.That(await Declined()).IsEqualTo("");

        await Save(new { autoDeclineFriendRequests = true, autoDeclineMinAccountAgeDays = 30 });
        await Assert.That(await Declined()).IsEqualTo("young");

        await Save(new { autoDeclineFriendRequests = true, autoDeclineMinTrustLevel = "User" });
        await Assert.That(await Declined()).IsEqualTo("visitor,tagged,newuser");

        await Save(new { autoDeclineFriendRequests = true, autoDeclineKeywords = new[] { "FREE nitro 1", "crypto/coins" } });
        await Assert.That(await Declined()).IsEqualTo("bio,pronouns");
        app.Vrchat.AssertCalled("PUT", "auth/user/notifications/not_bio/hide");

        // Someone met by name whose id says nothing here is not judged by the namesake's profile.
        await Assert.That(await automation.DeclineFriendRequestAsync(app.AccountId!, new VrchatNotification { Id = "not_named", Type = "friendRequest", SenderUserId = "usr_unknown", SenderUsername = "bio" }, CancellationToken.None)).IsFalse();
        foreach (var who in everyone)
        {
            app.Vrchat.AssertNotCalled("GET", "users/usr_" + who);
            app.Vrchat.AssertNotCalled("GET", "profile/usr_" + who);
        }
    }

    [Test]
    public async Task Sender_filters_are_saved_within_their_limits()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        async Task<AccountSettings> Save(object settings)
        {
            var response = await app.Api.PutAsJsonAsync(app.AccountPath("settings"), settings);
            await Assert.That(response.IsSuccessStatusCode).IsTrue();
            return (await response.Content.ReadFromJsonAsync<AccountSettings>())!;
        }

        var saved = await Save(new
        {
            autoDeclineMinAccountAgeDays = -1, autoDeclineMinTrustLevel = "Visitor",
            autoDeclineKeywords = new[] { " spam ", "", "SPAM", new string('x', 513), "free nitro" },
        });
        await Assert.That((saved.AutoDeclineMinAccountAgeDays, saved.AutoDeclineMinTrustLevel, string.Join("|", saved.AutoDeclineKeywords))).IsEqualTo((0, "Off", "spam|free nitro"));

        saved = await Save(new { autoDeclineMinAccountAgeDays = 99999, autoDeclineMinTrustLevel = "Known User", autoDeclineKeywords = Array.Empty<string>() });
        await Assert.That((saved.AutoDeclineMinAccountAgeDays, saved.AutoDeclineMinTrustLevel, saved.AutoDeclineKeywords.Length)).IsEqualTo((3650, "Known User", 0));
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
