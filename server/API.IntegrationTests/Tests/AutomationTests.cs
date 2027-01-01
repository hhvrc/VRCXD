using VRCX.Common.Services.Presence;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Testing;
using VrchatNotification = VRCX.Vrchat.Models.Notification;

namespace VRCX.API.IntegrationTests.Tests;

// Auto Status and Invites, against the fake VRChat. The background loop does not run in tests,
// so each check calls what it calls.
public sealed class AutomationTests
{
    private const string Account = "usr_auto";
    private const string Friend = "usr_autofriend";
    private const string Location = "wrld_auto:123";
    private const string Client = "client_auto";

    private static AccountAutomation Automation(VrcxScenario app) => app.Services.GetRequiredService<AccountAutomation>();
    private static GameClientRegistry Clients(VrcxScenario app) => app.Services.GetRequiredService<GameClientRegistry>();

    private static string Me(string status) =>
        $$"""{"id":"{{Account}}","displayName":"Auto","username":"auto","status":"{{status}}","tags":[],"onlineFriends":[],"activeFriends":[],"friendGroupNames":[]}""";

    private static int CallCount(VrcxScenario app, string call)
    {
        lock (app.Vrchat.Calls) return app.Vrchat.Calls.Count(c => c == call);
    }

    private static async Task<HttpClient> SetUpAsync(VrcxScenario app)
    {
        app.Vrchat
            .Json("auth/user", Me("active"))
            .Json("auth/user/friends?offline=false&n=100&offset=0", $$"""[{"id":"{{Friend}}","displayName":"AutoFriend","location":"offline","tags":[],"status":"active"}]""")
            .Json("auth/user/friends?offline=true&n=100&offset=0", "[]")
            .Json($"users/{Account}/groups", "[]")
            .Json("favorite/groups?n=100", "[]")
            .Json("favorites?n=100&offset=0", "[]")
            .Json("auth/user/playermoderations", "[]")
            .Json("userNotes?n=100&offset=0", "[]")
            .Json("auth/user/notifications?n=100&offset=0", "[]")
            .Json("notifications?n=100&offset=0", "[]")
            .Json("worlds/wrld_auto", """{"id":"wrld_auto","name":"Auto World","tags":[]}""");
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "auto", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await client.PostAsync($"/1/accounts/{Account}/sync", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await using var db = app.CreateDbContext();
        var store = app.Services.GetRequiredService<VrchatStore>();
        await store.EnsureInstanceAsync(db, VrchatLocation.Parse(Location), DateTimeOffset.UtcNow, CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"DELETE FROM stored_instance_visits WHERE instance_location = {Location}");
        await db.Favorites.Where(f => f.OwnerUserId == Account).ExecuteDeleteAsync();
        await db.GameLogClients.Where(c => c.ClientId == Client).ExecuteDeleteAsync();
        db.GameLogClients.Add(new GameLogClient { ClientId = Client, AccountId = Account, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
        db.InstanceVisits.Add(new InstanceVisit { UserId = Account, InstanceLocation = Location, JoinedAt = DateTimeOffset.UtcNow, Source = VisitSource.GameLog });
        await db.SaveChangesAsync();
        await app.Services.GetRequiredService<IGameClientState>().SetAsync(Client, new GameClientLive(Location, DateTimeOffset.UtcNow), CancellationToken.None);
        return client;
    }

    private static async Task AddFriendVisitAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        db.InstanceVisits.Add(new InstanceVisit { UserId = Friend, InstanceLocation = Location, JoinedAt = DateTimeOffset.UtcNow, Source = VisitSource.GameLog });
        await db.SaveChangesAsync();
    }

    // Auto state change set the status from who shares the instance.
    [Test, Regressions.Pr(590), Regressions.Issue(934), Regressions.Issue(1014)]
    public async Task Pr_590_status_follows_who_shares_the_instance()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await SetUpAsync(app);
        var settings = $"/1/accounts/{Account}/settings";
        var ct = CancellationToken.None;
        var put = $"PUT users/{Account}";
        var before = CallCount(app, put);

        // Off by default, whatever the instance looks like.
        await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsNull();

        await client.PutAsJsonAsync(settings, new { autoStateChangeEnabled = true });
        // No desktop app connected means no game.
        await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsNull();

        Clients(app).Connected(Client);
        try
        {
            app.Vrchat.Json($"users/{Account}", Me("join me"));
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsEqualTo("join me");
            await Assert.That(CallCount(app, put)).IsEqualTo(before + 1);

            // Already right: nothing more is sent.
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsNull();
            await Assert.That(CallCount(app, put)).IsEqualTo(before + 1);

            await AddFriendVisitAsync(app);
            app.Vrchat.Json($"users/{Account}", Me("busy"));
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsEqualTo("busy");

            // Only friends in a chosen favorite group count, and this friend is in none.
            await client.PutAsJsonAsync(settings, new { autoStateChangeEnabled = true, autoStateChangeNoFriends = true, autoStateChangeGroups = new[] { "group_0" } });
            app.Vrchat.Json($"users/{Account}", Me("join me"));
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsEqualTo("join me");

            // One friend is company: the account is not its own friend. A custom status
            // can make the account more accessible with company than it was alone.
            await client.PutAsJsonAsync(settings, new { autoStateChangeEnabled = true, autoStateChangeNoFriends = true, autoStateChangeAloneStatus = "busy", autoStateChangeCompanyStatus = "ask me" });
            app.Vrchat.Json($"users/{Account}", Me("ask me"));
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsEqualTo("ask me");

            // Outside the chosen instance types nothing changes.
            await client.PutAsJsonAsync(settings, new { autoStateChangeEnabled = true, autoStateChangeAloneStatus = "ask me", autoStateChangeInstanceTypes = new[] { "invite" } });
            await Assert.That(await Automation(app).UpdateStatusAsync(Account, ct)).IsNull();
        }
        finally
        {
            Clients(app).Disconnected(Client);
            await client.PutAsJsonAsync(settings, new { });
        }
    }

    // Auto accept for "VRCX Favorites" with picked groups answered nobody (issue 889), later only
    // members of local groups and not of the account's VRChat groups (issue 1751). PR 999 also hides
    // the request once answered.
    [Test, Regressions.Issue(640), Regressions.Issue(889), Regressions.Pr(890), Regressions.Pr(999), Regressions.Issue(1751)]
    public async Task Issue_889_invite_requests_from_the_selected_vrchat_favorite_groups_are_answered_and_hidden()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await SetUpAsync(app);
        var settings = $"/1/accounts/{Account}/settings";
        var ct = CancellationToken.None;
        var request = new VrchatNotification { Id = "not_auto", Type = "requestInvite", SenderUserId = Friend, SenderUsername = "AutoFriend" };
        var invite = $"POST invite/{Friend}";
        var before = CallCount(app, invite);
        app.Vrchat
            .Json($"invite/{Friend}", """{"id":"not_sent"}""")
            .Json("auth/user/notifications/not_auto/hide", """{"id":"not_auto"}""");

        Clients(app).Connected(Client);
        try
        {
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsFalse();

            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "All Favorites" });
            // Not a favorite yet.
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsFalse();

            // A new favorite must take effect before the next sync, as in upstream #890.
            app.Vrchat.Json("favorites", $$$"""{"id":"fvrt_auto","type":"friend","favoriteId":"{{{Friend}}}","tags":["group_0"]}""");
            var added = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites", new { type = "friend", targetId = Friend, group = "group_0" });
            added.EnsureSuccessStatusCode();
            await Assert.That(CallCount(app, "POST favorites")).IsEqualTo(1);

            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "All Favorites", autoAcceptInviteStatuses = new[] { "ask me" } });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsFalse();

            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "Selected Favorites", autoAcceptInviteGroups = new[] { "group_1" } });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsFalse();
            await Assert.That(CallCount(app, invite)).IsEqualTo(before);

            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "Selected Favorites", autoAcceptInviteGroups = new[] { "group_0" } });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsTrue();
            await Assert.That(CallCount(app, invite)).IsEqualTo(before + 1);
            await Assert.That(CallCount(app, "PUT auth/user/notifications/not_auto/hide")).IsGreaterThanOrEqualTo(1);
        }
        finally
        {
            Clients(app).Disconnected(Client);
            await client.PutAsJsonAsync(settings, new { });
        }
    }

    // Auto accept for invite requests answers a favorite's request and no one else's.
    [Test, Regressions.Pr(797), Regressions.Issue(691)]
    public async Task Pr_797_invite_requests_count_local_favorite_groups_and_the_originals_keys()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await SetUpAsync(app);
        var settings = $"/1/accounts/{Account}/settings";
        var ct = CancellationToken.None;
        var request = new VrchatNotification { Id = "not_local", Type = "requestInvite", SenderUserId = Friend, SenderUsername = "AutoFriend" };
        var invite = $"POST invite/{Friend}";
        app.Vrchat
            .Json($"invite/{Friend}", """{"id":"not_sent"}""")
            .Json("auth/user/notifications/not_local/hide", """{"id":"not_local"}""");
        await using (var db = app.CreateDbContext())
        {
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = Account, Type = FavoriteType.Friend, GroupName = "Close", TargetId = Friend, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        Clients(app).Connected(Client);
        try
        {
            var before = CallCount(app, invite);
            // A VRChat group the friend is not in, by the original's key.
            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "Selected Favorites", autoAcceptInviteGroups = new[] { "friend:group_2" } });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsFalse();
            await Assert.That(CallCount(app, invite)).IsEqualTo(before);

            // Only in a local group: All Favorites and that local group both count, as in the original.
            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "All Favorites" });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsTrue();
            await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "Selected Favorites", autoAcceptInviteGroups = new[] { "local:Close" } });
            await Assert.That(await Automation(app).AnswerInviteRequestAsync(Account, request, ct)).IsTrue();
            await Assert.That(CallCount(app, invite)).IsEqualTo(before + 2);
        }
        finally
        {
            Clients(app).Disconnected(Client);
            await client.PutAsJsonAsync(settings, new { });
        }
    }

    // Auto accept went on inviting people while the user was on Do Not Disturb. With the statuses
    // chosen, a busy account answers nothing until it changes back.
    [Test, Regressions.Issue(1924)]
    public async Task Issue_1924_auto_accept_pauses_while_the_status_is_one_not_chosen()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await SetUpAsync(app);
        app.Pipeline.AccountId = Account;
        var friend = app.Vrchat.User(Friend, "AutoFriend");
        app.Vrchat.Json($"invite/{Friend}", """{"id":"not_sent"}""");
        var settings = $"/1/accounts/{Account}/settings";
        await client.PutAsJsonAsync(settings, new { autoAcceptInviteRequests = "All Favorites", autoAcceptInviteStatuses = new[] { "join me", "active", "ask me" } });
        await using (var db = app.CreateDbContext())
        {
            db.Favorites.Add(new Favorite { Id = "fvrt_dnd", OwnerUserId = Account, Type = FavoriteType.Friend, TargetId = Friend, GroupName = "group_0", FirstSeenAt = DateTimeOffset.UtcNow, FetchedAt = DateTimeOffset.UtcNow });
            db.Users.Single(u => u.Id == Account).Status = "busy";
            await db.SaveChangesAsync();
        }

        Clients(app).Connected(Client);
        try
        {
            await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", friend));
            app.Vrchat.AssertNotCalled("POST", $"invite/{Friend}");

            await using (var db = app.CreateDbContext())
            {
                db.Users.Single(u => u.Id == Account).Status = "active";
                await db.SaveChangesAsync();
            }
            await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", friend));
            app.Vrchat.AssertCalled("POST", $"invite/{Friend}");
        }
        finally
        {
            Clients(app).Disconnected(Client);
            await client.PutAsJsonAsync(settings, new { });
        }
    }
}
