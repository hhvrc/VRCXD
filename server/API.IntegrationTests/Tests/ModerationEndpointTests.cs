using System.Net;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The moderation endpoints answer through Common/Features/Moderation since they left the accounts
// controller. The routes, statuses and problem types are the contract and did not change with the
// move; these pin the problems no other test asks for.
public sealed class ModerationEndpointTests
{
    [Test]
    public async Task The_list_of_an_unknown_account_answers_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/accounts/usr_nobody/moderations"))).IsEqualTo((HttpStatusCode.NotFound, "Account.NotFound"));
        await Assert.That((await app.GetJsonAsync(app.AccountPath("moderations"))).GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task Actions_without_a_live_session_answer_no_live_session_and_do_not_call_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] requests =
        [
            app.Api.PostAsync("/1/accounts/usr_nobody/moderations/usr_x/block", null),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/moderations/usr_x/block"),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/moderations/mute"),
            app.Api.PostAsync("/1/accounts/usr_nobody/moderations/refresh", null),
        ];
        foreach (var request in requests)
            await Assert.That(await VrcxScenario.ProblemAsync(request)).IsEqualTo((HttpStatusCode.Conflict, "Account.NoLiveSession"));
        app.Vrchat.AssertNotCalled("POST", "auth/user/playermoderations");
    }

    // Blocking someone the server had never stored recorded nothing until the next full sync, so the
    // moderation list and the player list did not show the block that had just been made. The
    // original's handleSendPlayerModeration lists it at once, whoever it is.
    [Test]
    public async Task Moderating_a_user_the_server_has_never_stored_is_listed_at_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var stranger = app.Vrchat.User("usr_moderation_stranger", "Stranger");
        await using (var db = app.CreateDbContext())
            await Assert.That(db.Users.Any(u => u.Id == stranger.Id)).IsFalse();
        app.Vrchat.ClearRequests();

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"moderations/{stranger.Id}/block"), null), "block");

        app.Vrchat.AssertCalled("POST", "auth/user/playermoderations");
        app.Vrchat.AssertNotCalled("GET", "auth/user/playermoderations");
        await using (var db = app.CreateDbContext())
        {
            var row = db.PlayerModerations.Single(m => m.OwnerUserId == app.AccountId && m.TargetUserId == stranger.Id);
            await Assert.That(row.Type).IsEqualTo("block");
            // Known by reference only, as the sync stores a moderated user it has not seen.
            var user = db.Users.Single(u => u.Id == stranger.Id);
            await Assert.That((user.DisplayName, user.IsStub)).IsEqualTo(("Stranger", true));
        }
        var listed = await app.GetJsonAsync(app.AccountPath("moderations"));
        await Assert.That(listed.ToString()).Contains(stranger.Id);

        // The sync that follows keeps the one row.
        await app.SyncAsync();
        await using (var db = app.CreateDbContext())
            await Assert.That(db.PlayerModerations.Count(m => m.OwnerUserId == app.AccountId && m.TargetUserId == stranger.Id)).IsEqualTo(1);
    }
}
