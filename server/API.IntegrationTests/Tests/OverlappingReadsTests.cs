using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.Features.Groups;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// Reads that do not depend on each other and are not paced (VrchatRatePolicy.Upstream sends them as
// they come) go out together, so a pop-up waits for the slower one instead of the sum. Each test
// holds one of VRChat's answers back and shows the other read went out while it waited, and that
// the requests are still exactly the ones that went out one after the other.
public sealed class OverlappingReadsTests
{
    private static Task<bool> CalledAsync(VrcxScenario app, string method, string path, int times = 1) =>
        VrcxScenario.EventuallyAsync(() => app.Vrchat.CountOf(method, path) >= times);

    [Test]
    public async Task The_avatar_popup_asks_for_the_avatar_and_the_avatar_moderations_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Avatar("avtr_overlap", "Overlap");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        var avatar = app.Vrchat.Hold("GET", "avatars/avtr_overlap");

        var details = app.Api.GetAsync(app.AccountPath("avatars/avtr_overlap/details"));
        await avatar.Arrived;
        var overlapped = await CalledAsync(app, "GET", "auth/user/avatarmoderations");
        avatar.Release();
        using var response = await details;

        await Assert.That(overlapped).IsTrue();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(body.GetProperty("avatar").GetProperty("name").GetString()).IsEqualTo("Overlap");
        await Assert.That(app.Vrchat.CountOf("GET", "avatars/avtr_overlap")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/avatarmoderations")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_users_refresh_asks_for_the_user_and_their_profile_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_overlap_alice", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        var user = app.Vrchat.Hold("GET", $"users/{alice.Id}");

        var refresh = app.Api.GetAsync($"/1/users/{alice.Id}?refresh=true&account={app.AccountId}");
        await user.Arrived;
        var overlapped = await CalledAsync(app, "GET", $"profile/{alice.Id}");
        user.Release();
        using var response = await refresh;

        await Assert.That(overlapped).IsTrue();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"profile/{alice.Id}")).IsEqualTo(1);
        // The profile is still stored, after the user, as it was when it was read after them.
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Users.FindAsync(alice.Id))!.ProfileFetchedAt).IsNotNull();
    }

    [Test]
    public async Task A_user_vrchat_does_not_have_is_not_stored_and_its_profile_answer_is_dropped()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var response = await app.Api.GetAsync($"/1/users/usr_overlap_gone?refresh=true&account={app.AccountId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        // Asked for beside the user, so it goes out even though the user turns out to be missing.
        await Assert.That(app.Vrchat.CountOf("GET", "users/usr_overlap_gone")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "profile/usr_overlap_gone")).IsEqualTo(1);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Users.FindAsync("usr_overlap_gone")).IsNull();
    }

    [Test]
    public async Task A_users_groups_and_the_group_they_represent_are_asked_for_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.User("usr_overlap_bob", "Bob");
        var club = app.Vrchat.Group("grp_overlap_club", "Club");
        app.Vrchat.Member(bob.Id, club, representing: true);
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        var groups = app.Vrchat.Hold("GET", $"users/{bob.Id}/groups");

        var read = app.Api.GetAsync(app.AccountPath($"users/{bob.Id}/groups"));
        await groups.Arrived;
        var overlapped = await CalledAsync(app, "GET", $"users/{bob.Id}/groups/represented");
        groups.Release();
        using var response = await read;

        await Assert.That(overlapped).IsTrue();
        var list = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        await Assert.That(list.Single().GetProperty("isRepresenting").GetBoolean()).IsTrue();
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}/groups")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}/groups/represented")).IsEqualTo(1);
    }

    [Test]
    public async Task The_new_instance_options_ask_for_the_groups_and_their_permissions_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat
            .Json($"users/{app.AccountId}/groups", """[{"id":"gmem_a","groupId":"grp_overlap","name":"Overlap"}]""")
            .Json($"users/{app.AccountId}/groups/permissions", """{"grp_overlap":["*"]}""");
        app.Vrchat.ClearRequests();
        var groups = app.Vrchat.Hold("GET", $"users/{app.AccountId}/groups");

        var read = app.Api.GetAsync(app.AccountPath("instances/options"));
        await groups.Arrived;
        var overlapped = await CalledAsync(app, "GET", $"users/{app.AccountId}/groups/permissions");
        groups.Release();
        using var response = await read;

        await Assert.That(overlapped).IsTrue();
        var options = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(options.GetProperty("groups")[0].GetProperty("canCreateInstance").GetBoolean()).IsTrue();
        // The account was read by the login a moment ago: that copy answers for it.
        app.Vrchat.AssertNotCalled("GET", "auth/user");
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task The_inventory_asks_for_the_global_items_beside_its_pages()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat
            .Json("inventory?n=100&offset=0&order=newest&notFlags=ugc", """{"data":[{"id":"inv_1","name":"Bundle","itemType":"bundle"}]}""")
            .Json("inventory?n=100&offset=100&order=newest&notFlags=ugc", """{"data":[]}""")
            .Json("inventory/global", """[{"id":"inv_g","name":"Global"}]""");
        app.Vrchat.ClearRequests();
        var pages = app.Vrchat.Hold("GET", "inventory");

        var read = app.Api.GetAsync(app.AccountPath("inventory"));
        await pages.Arrived;
        var overlapped = await CalledAsync(app, "GET", "inventory/global");
        // The pages stay one after another: the second waits for the first.
        var secondPageEarly = app.Vrchat.Calls.Contains("GET inventory?n=100&offset=100&order=newest&notFlags=ugc");
        pages.Release();
        using var response = await read;

        await Assert.That(overlapped).IsTrue();
        await Assert.That(secondPageEarly).IsFalse();
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
        await Assert.That(items).IsEquivalentTo(new[] { "inv_1", "inv_g" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(app.Vrchat.CountOf("GET", "inventory")).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", "inventory/global")).IsEqualTo(1);
    }

    [Test]
    public async Task The_sidebars_unknown_groups_are_read_a_few_at_a_time_and_each_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var ids = Enumerable.Range(1, GroupStore.FetchConcurrency + 2).Select(i => $"grp_overlap_{i}").ToList();
        var instances = new System.Text.Json.Nodes.JsonArray();
        foreach (var id in ids)
        {
            app.Vrchat.Group(id, id);
            var location = $"wrld_overlap:{id}~group({id})~groupAccessType(public)";
            instances.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = location, ["location"] = location, ["worldId"] = "wrld_overlap", ["instanceId"] = location.Split(':')[1], ["ownerId"] = id, ["n_users"] = 1, ["capacity"] = 16 });
        }
        app.Vrchat.Json($"users/{app.AccountId}/instances/groups", new System.Text.Json.Nodes.JsonObject { ["instances"] = instances }.ToJsonString());
        app.Vrchat.ClearRequests();
        var holds = ids.Select(id => app.Vrchat.Hold("GET", $"groups/{id}")).ToList();

        var read = app.Api.GetAsync(app.AccountPath("group-instances"));
        var full = await VrcxScenario.EventuallyAsync(() => GroupReads(app) == GroupStore.FetchConcurrency);
        // No more than that many wait on VRChat at once.
        await Task.Delay(200);
        var atOnce = GroupReads(app);
        foreach (var hold in holds) hold.Release();
        using var response = await read;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(full).IsTrue();
        await Assert.That(atOnce).IsEqualTo(GroupStore.FetchConcurrency);
        var list = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(g => g.GetProperty("groupId").GetString()!).ToList();
        await Assert.That(list).IsEquivalentTo(ids);
        foreach (var id in ids) await Assert.That(app.Vrchat.CountOf("GET", $"groups/{id}")).IsEqualTo(1);

        // Kept, so the next read asks VRChat for none of them.
        app.Vrchat.ClearRequests();
        await app.GetJsonAsync(app.AccountPath("group-instances"));
        await Assert.That(app.Vrchat.Requests.Count(r => r.Path.StartsWith("groups/", StringComparison.Ordinal))).IsEqualTo(0);
    }

    private static int GroupReads(VrcxScenario app) => app.Vrchat.Requests.Count(r => r.Path.StartsWith("groups/grp_overlap_", StringComparison.Ordinal));
}
