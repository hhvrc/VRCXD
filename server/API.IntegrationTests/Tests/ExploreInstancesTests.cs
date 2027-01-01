using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The original's Explore Instances page (upstream 0ab47294): the discover shelves and a shelf's
// pages, asked of VRChat exactly as its useExploreInstances asks, and handed back untouched.
public sealed class ExploreInstancesTests
{
    private const string Shelf = "ip_shelf_popular";

    // An instance as a discover shelf lists it: the fields the original's ExploreInstanceCard reads.
    private static JsonObject Instance(int index) => new()
    {
        ["id"] = $"wrld_explore_{index}:{index}~region(eu)",
        ["location"] = $"wrld_explore_{index}:{index}~region(eu)",
        ["world"] = new JsonObject { ["id"] = $"wrld_explore_{index}", ["name"] = $"World {index}", ["thumbnailImageUrl"] = $"https://example.invalid/world-{index}.png" },
        ["displayName"] = $"Room {index}",
        ["ownerId"] = "grp_explore_owner",
        ["ownerName"] = "Explorers",
        ["ownerIconUrl"] = "https://example.invalid/group.png",
        ["categoryId"] = "icat_music",
        ["vibeIds"] = new JsonArray("ivib_chill"),
        ["dominantLanguage"] = "eng",
        ["userCount"] = 12 + index,
        ["capacity"] = 40,
        ["userIcons"] = new JsonArray("https://example.invalid/icon-a.png", "https://example.invalid/icon-b.png"),
        ["friendOccupants"] = new JsonArray(),
    };

    [Test]
    public async Task The_shelves_are_asked_for_as_the_original_asks_and_passed_through()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.ContentShelf(Shelf, "Popular", priority: 2, pageSize: 12, subtitle: "Busy right now");
        app.Vrchat.ContentShelf("ip_shelf_events", " Events ", kind: "calendarDiscover", priority: 1);
        app.Vrchat.ContentShelf("ip_shelf_off", "Hidden", enabled: false);
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var shelves = await app.GetJsonAsync(app.AccountPath("explore/shelves"));

        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(["GET infoPush?require=content-shelf&include=user-all&discover=true"]);
        // Which shelves show, and in what order, is the page's to decide, as in the original: nothing is dropped or sorted here.
        await Assert.That(shelves.EnumerateArray().Select(s => s.GetProperty("id").GetString()!).ToArray()).IsEquivalentTo([Shelf, "ip_shelf_events", "ip_shelf_off"]);
        var popular = shelves[0];
        await Assert.That(popular.GetProperty("type").GetString()).IsEqualTo("ContentShelf");
        await Assert.That(popular.GetProperty("isEnabled").GetBoolean()).IsTrue();
        await Assert.That(popular.GetProperty("priority").GetInt32()).IsEqualTo(2);
        await Assert.That(popular.GetProperty("data").GetProperty("subtitle").GetString()).IsEqualTo("Busy right now");
        await Assert.That(popular.GetProperty("data").GetProperty("contentSource").GetProperty("kind").GetString()).IsEqualTo("instanceDiscover");
        await Assert.That(popular.GetProperty("data").GetProperty("contentSource").GetProperty("pagination").GetProperty("pageSize").GetInt32()).IsEqualTo(12);
        await Assert.That(shelves[2].GetProperty("isEnabled").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task A_shelfs_first_page_asks_for_five_in_english_and_no_cursor()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.ContentShelf(Shelf, "Popular", pageSize: 12);
        app.Vrchat.ShelfContent(Shelf, Enumerable.Range(0, 8).Select(Instance).ToArray());
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var page = await app.GetJsonAsync(app.AccountPath($"explore/shelves/{Shelf}/content"));

        await Assert.That(app.Vrchat.Calls).IsEquivalentTo([$"GET infoPush/{Shelf}/content?n=5&languageCode=en"]);
        await Assert.That(page.GetProperty("results").GetArrayLength()).IsEqualTo(5);
        await Assert.That(page.GetProperty("nextCursor").GetString()).IsEqualTo("cursor_5");
        var first = page.GetProperty("results")[0];
        await Assert.That(first.GetProperty("location").GetString()).IsEqualTo("wrld_explore_0:0~region(eu)");
        await Assert.That(first.GetProperty("world").GetProperty("thumbnailImageUrl").GetString()).IsEqualTo("https://example.invalid/world-0.png");
        await Assert.That(first.GetProperty("ownerIconUrl").GetString()).IsEqualTo("https://example.invalid/group.png");
        await Assert.That(first.GetProperty("userIcons").GetArrayLength()).IsEqualTo(2);
        await Assert.That(first.GetProperty("vibeIds")[0].GetString()).IsEqualTo("ivib_chill");
    }

    [Test]
    public async Task Load_more_sends_the_shelfs_page_size_and_the_cursor_and_the_last_page_has_no_cursor()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.ContentShelf(Shelf, "Popular", pageSize: 12);
        app.Vrchat.ShelfContent(Shelf, Enumerable.Range(0, 8).Select(Instance).ToArray());
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var page = await app.GetJsonAsync(app.AccountPath($"explore/shelves/{Shelf}/content?n=12&nextCursor=cursor_5"));

        await Assert.That(app.Vrchat.Calls).IsEquivalentTo([$"GET infoPush/{Shelf}/content?n=12&languageCode=en&nextCursor=cursor_5"]);
        await Assert.That(page.GetProperty("results").EnumerateArray().Select(i => i.GetProperty("displayName").GetString()!).ToArray()).IsEquivalentTo(["Room 5", "Room 6", "Room 7"]);
        await Assert.That(page.TryGetProperty("nextCursor", out _)).IsFalse();
    }

    [Test]
    public async Task A_cursor_and_a_shelf_id_are_escaped_on_the_way_to_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("infoPush/ip%20shelf/content", """{"results":[]}""");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        await app.GetJsonAsync(app.AccountPath("explore/shelves/ip%20shelf/content?nextCursor=a%2Bb%3D%3D%26n%3D1"));

        var call = app.Vrchat.AssertCalled("GET", "infoPush/ip%20shelf/content");
        await Assert.That(call.Query).IsEqualTo("?n=5&languageCode=en&nextCursor=a%2Bb%3D%3D%26n%3D1");
    }

    // The same commit shows the owning group's icon on a calendar event card with no banner, so the
    // calendar keeps the icon where VRChat sends one, and following an event answers with it too.
    [Test]
    public async Task The_calendar_and_a_followed_event_keep_the_owning_groups_icon()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string calendarEvent = """{"id":"cal_explore_1","ownerId":"grp_explore_owner","ownerIconUrl":"https://example.invalid/group.png","title":"Meetup","userInterest":{"isFollowing":true}}""";
        app.Vrchat.Group("grp_explore_owner", "Explorers");
        app.Vrchat.Json("GET", "calendar/featured", $$"""{"results":[{{calendarEvent}},{"id":"cal_explore_2","ownerId":"grp_explore_owner","title":"Plain"}]}""");
        app.Vrchat.Json("POST", "calendar/grp_explore_owner/cal_explore_1/follow", calendarEvent);
        await app.LoginAsync();

        var month = await app.GetJsonAsync(app.AccountPath("calendar/featured?date=2026-12-01"));
        var followed = await app.Api.PostAsJsonAsync(app.AccountPath("calendar/grp_explore_owner/cal_explore_1/follow"), new { isFollowing = true });

        await Assert.That(month.GetProperty("events")[0].GetProperty("ownerIconUrl").GetString()).IsEqualTo("https://example.invalid/group.png");
        await Assert.That(month.GetProperty("events")[1].TryGetProperty("ownerIconUrl", out var none) && none.ValueKind != JsonValueKind.Null).IsFalse();
        var answer = JsonDocument.Parse(await followed.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(answer.GetProperty("ownerIconUrl").GetString()).IsEqualTo("https://example.invalid/group.png");
        await Assert.That(answer.GetProperty("userInterest").GetProperty("isFollowing").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task A_shelf_vrchat_refuses_is_a_problem_and_no_session_is_a_conflict()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Fail("GET", "infoPush/ip_shelf_gone/content", HttpStatusCode.NotFound, "Not found");
        await app.LoginAsync();

        var gone = await app.Api.GetAsync(app.AccountPath("explore/shelves/ip_shelf_gone/content"));
        var nobody = await app.Api.GetAsync("/1/accounts/usr_nobody/explore/shelves");

        await Assert.That(gone.IsSuccessStatusCode).IsFalse();
        await Assert.That(nobody.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(JsonDocument.Parse(await nobody.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString()).IsEqualTo("Account.NoLiveSession");
    }
}
