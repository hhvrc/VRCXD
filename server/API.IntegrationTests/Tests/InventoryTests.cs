using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The Inventory tool's reads and writes, checked against the fake VRChat.
public sealed class InventoryTests
{
    private const string Account = "usr_inv";
    private const string Base = $"/1/accounts/{Account}";

    private static async Task<HttpClient> LoginAsync(VrcxScenario app)
    {
        app.Vrchat
            .Json("auth/user", $$"""{"id":"{{Account}}","displayName":"Inv","username":"inv","status":"active","tags":["system_supporter"],"userIcon":"https://api.vrchat.cloud/api/1/file/file_icon/1","onlineFriends":[],"activeFriends":[],"friendGroupNames":[]}""")
            .Json("auth/user/friends?offline=false&n=100&offset=0", "[]")
            .Json("auth/user/friends?offline=true&n=100&offset=0", "[]")
            .Json($"users/{Account}/groups", "[]")
            .Json("favorite/groups?n=100", "[]")
            .Json("favorites?n=100&offset=0", "[]")
            .Json("auth/user/playermoderations", "[]")
            .Json("userNotes?n=100&offset=0", "[]")
            .Json("auth/user/notifications?n=100&offset=0", "[]")
            .Json("notifications?n=100&offset=0", "[]");
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "inv", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return client;
    }

    private static bool Called(VrcxScenario app, string call)
    {
        lock (app.Vrchat.Calls) return app.Vrchat.Calls.Contains(call);
    }

    private static MultipartFormDataContent Png(string field)
    {
        var image = new ByteArrayContent([1, 2, 3]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new MultipartFormDataContent { { image, field, "blob" } };
    }

    [Test]
    public async Task Files_list_newest_first_upload_and_delete()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("auth/permissions", """[{"name":"permission-user-gallery","data":{"max":100}},{"name":"other","data":{}}]""")
            .Json("files?tag=gallery&n=100", """[{"id":"file_old","versions":[{"version":1,"file":{"url":"https://img/old"}}]},{"id":"file_new","versions":[{"version":1},{"version":2,"file":{"url":"https://img/new"}}]}]""")
            .Json("file/image", """{"id":"file_up","versions":[{"version":1,"file":{"url":"https://img/up"}}]}""")
            .Json("file/file_old", "{}")
            .Json($"profile/{Account}", "{}");
        using var client = await LoginAsync(app);

        var info = await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/info");
        await Assert.That(info.GetProperty("isSupporter").GetBoolean()).IsTrue();
        await Assert.That(info.GetProperty("limits").GetProperty("gallery").GetInt32()).IsEqualTo(100);
        await Assert.That(info.GetProperty("limits").GetProperty("icons").GetInt32()).IsEqualTo(18);

        var files = await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/files/gallery");
        await Assert.That(files[0].GetProperty("id").GetString()).IsEqualTo("file_new");
        await Assert.That(files[0].GetProperty("url").GetString()).IsEqualTo("https://img/new");

        using var form = Png("file");
        form.Add(new StringContent("emoji"), "tag");
        form.Add(new StringContent("4"), "frames");
        var uploaded = await client.PostAsync($"{Base}/gallery/files", form);
        await Assert.That(uploaded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Called(app, "POST file/image")).IsTrue();

        await Assert.That((await client.DeleteAsync($"{Base}/gallery/files/file_old")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(Called(app, "DELETE file/file_old")).IsTrue();

        var icon = await client.PutAsJsonAsync($"{Base}/gallery/icon", new { fileId = "file_new" });
        var body = await icon.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(body.GetProperty("userIcon").GetString()).IsEqualTo("https://api.vrchat.cloud/api/1/file/file_new/1");
        await Assert.That(Called(app, $"PUT profile/{Account}")).IsTrue();
    }

    [Test]
    public async Task Prints_keep_their_favorites_here()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json($"prints/user/{Account}?n=100", """[{"id":"prnt_a","timestamp":"2026-01-01T00:00:00Z","files":{"image":"https://img/a"}},{"id":"prnt_b","timestamp":"2026-02-01T00:00:00Z","files":{"image":"https://img/b"}}]""")
            .Json("prints", """{"id":"prnt_new"}""")
            .Json("prints/prnt_a", "{}");
        using var client = await LoginAsync(app);

        await Assert.That((await client.PutAsync($"{Base}/gallery/prints/prnt_a/favorite", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await client.PutAsync($"{Base}/gallery/prints/prnt_a/favorite", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/prints");
        await Assert.That(list.GetProperty("prints")[0].GetProperty("id").GetString()).IsEqualTo("prnt_b");
        await Assert.That(list.GetProperty("favorites")[0].GetString()).IsEqualTo("prnt_a");

        await Assert.That((await client.DeleteAsync($"{Base}/gallery/prints/prnt_a/favorite")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        list = await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/prints");
        await Assert.That(list.GetProperty("favorites").GetArrayLength()).IsEqualTo(0);

        using var form = Png("image");
        form.Add(new StringContent("hello"), "note");
        form.Add(new StringContent("2026-11-01T10:00:00"), "timestamp");
        await Assert.That((await client.PostAsync($"{Base}/gallery/prints", form)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Called(app, "POST prints")).IsTrue();

        await Assert.That((await client.DeleteAsync($"{Base}/gallery/prints/prnt_a")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(Called(app, "DELETE prints/prnt_a")).IsTrue();
    }

    [Test]
    public async Task Inventory_pages_adds_global_items_and_can_consume_and_redeem()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("inventory?n=100&offset=0&order=newest&notFlags=ugc", """{"data":[{"id":"inv_1","name":"Bundle","itemType":"bundle","created_at":"2026-01-01T00:00:00Z"}]}""")
            .Json("inventory?n=100&offset=100&order=newest&notFlags=ugc", """{"data":[]}""")
            .Json("inventory/global", """[{"id":"inv_g","name":"Global"}]""")
            .Json("inventory/inv_1/consume", "{}")
            .Json("reward/redeem", "[]");
        using var client = await LoginAsync(app);

        var items = await client.GetFromJsonAsync<JsonElement>($"{Base}/inventory");
        await Assert.That(items.GetArrayLength()).IsEqualTo(2);
        await Assert.That(items[1].GetProperty("id").GetString()).IsEqualTo("inv_g");

        await Assert.That((await client.PostAsync($"{Base}/inventory/inv_1/consume", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(Called(app, "PUT inventory/inv_1/consume")).IsTrue();

        await Assert.That((await client.PostAsJsonAsync($"{Base}/inventory/redeem", new { code = " ABC " })).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(Called(app, "POST reward/redeem")).IsTrue();
    }

    // Upstream 71e5dce7: the Inventory tab asks VRChat for one type and for the archived items or
    // the others, and adds only the global items of that type, and none to the archived list.
    [Test]
    public async Task Inventory_tab_filters_by_type_and_archived_as_the_original()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("inventory?n=100&offset=0&order=newest&notFlags=ugc&archived=false&types=iconFrame", """{"data":[{"id":"inv_frame","itemType":"iconFrame","isSeen":false,"metadata":{"assets":[{"type":"base","url":"https://img/frame"}]}}]}""")
            .Json("inventory?n=100&offset=100&order=newest&notFlags=ugc&archived=false&types=iconFrame", """{"data":[]}""")
            .Json("inventory?n=100&offset=0&order=newest&notFlags=ugc&archived=true", """{"data":[{"id":"inv_old","itemType":"sticker","isArchived":true}]}""")
            .Json("inventory?n=100&offset=100&order=newest&notFlags=ugc&archived=true", """{"data":[]}""")
            .Json("inventory/global", """[{"id":"inv_g_frame","itemType":"iconFrame"},{"id":"inv_g_drone","itemType":"droneSkin"}]""");
        using var client = await LoginAsync(app);

        var frames = await client.GetFromJsonAsync<JsonElement>($"{Base}/inventory?type=iconFrame&archived=false");
        await Assert.That(frames.EnumerateArray().Select(i => i.GetProperty("id").GetString()!)).IsEquivalentTo(new[] { "inv_frame", "inv_g_frame" });
        await Assert.That(frames[0].GetProperty("isSeen").GetBoolean()).IsFalse();
        await Assert.That(frames[0].GetProperty("isGlobal").GetBoolean()).IsFalse();
        await Assert.That(frames[1].GetProperty("isGlobal").GetBoolean()).IsTrue();
        // The cosmetic's own images, for the hover preview.
        await Assert.That(frames[0].GetProperty("metadata").GetProperty("assets")[0].GetProperty("url").GetString()).IsEqualTo("https://img/frame");

        app.Vrchat.ClearRequests();
        var archived = await client.GetFromJsonAsync<JsonElement>($"{Base}/inventory?archived=true");
        await Assert.That(archived.EnumerateArray().Select(i => i.GetProperty("id").GetString()!)).IsEquivalentTo(new[] { "inv_old" });
        await Assert.That(Called(app, "GET inventory/global")).IsFalse();
    }

    [Test]
    public async Task Inventory_items_are_marked_seen_and_archived_through_put_inventory()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await LoginAsync(app);

        await Assert.That((await client.PutAsync($"{Base}/inventory/inv_1/seen", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Bodies["PUT inventory/inv_1"]).IsEqualTo("""{"isSeen":true}""");

        await Assert.That((await client.PutAsJsonAsync($"{Base}/inventory/inv_1/archived", new { archived = true })).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Bodies["PUT inventory/inv_1"]).IsEqualTo("""{"isArchived":true}""");

        await Assert.That((await client.PutAsJsonAsync($"{Base}/inventory/inv_1/archived", new { archived = false })).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Bodies["PUT inventory/inv_1"]).IsEqualTo("""{"isArchived":false}""");
    }

    // Upstream 71e5dce7: emojis and stickers are read from the inventory, VRChat's own with the
    // user's, and each keeps the file id its image lives in, which is what deleting removes.
    [Test]
    public async Task Emojis_come_from_the_inventory_with_their_file_ids()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("inventory?n=100&offset=0&order=newest&types=emoji&archived=false", """
                {"data":[
                  {"id":"inv_mine","name":"Mine","flags":["ugc"],"imageUrl":"https://api.vrchat.cloud/api/1/file/file_fromurl/1/file","metadata":{"fileId":"file_mine","imageUrl":"https://img/mine","frames":4,"framesOverTime":10,"loopStyle":"pingpong","animationStyle":"bats"}},
                  {"id":"inv_vrc","name":"Wave","imageUrl":"https://api.vrchat.cloud/api/1/file/file_wave/1/file"}
                ]}
                """)
            .Json("inventory?n=100&offset=100&order=newest&types=emoji&archived=false", """{"data":[]}""");
        using var client = await LoginAsync(app);

        var emojis = await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/items/emoji");

        await Assert.That(emojis.GetArrayLength()).IsEqualTo(2);
        var mine = emojis[0];
        await Assert.That(mine.GetProperty("id").GetString()).IsEqualTo("inv_mine");
        await Assert.That(mine.GetProperty("fileId").GetString()).IsEqualTo("file_mine");
        await Assert.That(mine.GetProperty("imageUrl").GetString()).IsEqualTo("https://img/mine");
        await Assert.That(mine.GetProperty("isUgc").GetBoolean()).IsTrue();
        await Assert.That(mine.GetProperty("frames").GetInt32()).IsEqualTo(4);
        await Assert.That(mine.GetProperty("framesOverTime").GetInt32()).IsEqualTo(10);
        await Assert.That(mine.GetProperty("loopStyle").GetString()).IsEqualTo("pingpong");
        var vrc = emojis[1];
        await Assert.That(vrc.GetProperty("fileId").GetString()).IsEqualTo("file_wave");
        await Assert.That(vrc.GetProperty("isUgc").GetBoolean()).IsFalse();
        await Assert.That(Called(app, "GET files?tag=emoji&n=100")).IsFalse();
    }

    // VRChat doubled the emoji and sticker slots and the page went on showing the old maximum.
    [Test, Regressions.Issue(1260)]
    public async Task Issue_1260_the_emoji_and_sticker_maximums_are_the_ones_vrchat_grants()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("auth/permissions", "[]");
        using var client = await LoginAsync(app);

        async Task<(int, int)> LimitsAsync()
        {
            var limits = (await client.GetFromJsonAsync<JsonElement>($"{Base}/gallery/info")).GetProperty("limits");
            return (limits.GetProperty("emoji").GetInt32(), limits.GetProperty("stickers").GetInt32());
        }
        await Assert.That(await LimitsAsync()).IsEqualTo((18, 18));

        app.Vrchat.Json("auth/permissions", """[{"name":"permission-user-emoji","data":{"max":36}},{"name":"permission-user-stickers","data":{"max":36}}]""");
        await Assert.That(await LimitsAsync()).IsEqualTo((36, 36));
    }
}
