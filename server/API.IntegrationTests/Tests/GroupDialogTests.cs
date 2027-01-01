using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The original's GroupDialog menu and Info tab: what reaches VRChat, and what comes back.
public sealed class GroupDialogTests
{
    private const string Group = "grp_dialog";

    private static async Task<VrcxScenario> StartAsync()
    {
        var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe("usr_me", "Me");
        await app.LoginAsync(sync: false);
        return app;
    }

    [Test]
    public async Task Details_keep_the_store_the_join_prompt_and_the_event_subscription()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", $"groups/{Group}", $$"""{"id":"{{Group}}","name":"Dialog","storeId":"store_1","allowGroupJoinPrompt":true,"myMember":{"isSubscribedToEventAnnouncements":false},"galleries":[{"id":"gal_1","name":"Pics","roleIdsToView":["grol_1"]}]}""")
            .Json("GET", $"users/usr_me/instances/groups/{Group}", """{"instances":[]}""");

        var details = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/details"));
        var group = details.GetProperty("group");

        await Assert.That(group.GetProperty("storeId").GetString()).IsEqualTo("store_1");
        await Assert.That(group.GetProperty("allowGroupJoinPrompt").GetBoolean()).IsTrue();
        await Assert.That(group.GetProperty("myMember").GetProperty("isSubscribedToEventAnnouncements").GetBoolean()).IsFalse();
        await Assert.That(group.GetProperty("galleries")[0].GetProperty("roleIdsToView")[0].GetString()).IsEqualTo("grol_1");
    }

    [Test]
    public async Task Deleting_a_group_sends_a_soft_delete()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("DELETE", $"groups/{Group}", """{"success":{"message":"ok"}}""");

        var response = await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Bodies[$"DELETE groups/{Group}"]).IsEqualTo("""{"hardDelete":false}""");
    }

    [Test]
    public async Task The_calendar_fetches_each_event_again_for_its_interest()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", $"calendar/{Group}", """{"results":[{"id":"cal_1","title":"One"},{"id":"cal_2","title":"Two"}]}""")
            .Json("GET", $"calendar/{Group}/cal_1", """{"id":"cal_1","title":"One","userInterest":{"isFollowing":true}}""")
            .Fail("GET", $"calendar/{Group}/cal_2", HttpStatusCode.NotFound);

        var events = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/calendar"));

        await Assert.That(events.GetArrayLength()).IsEqualTo(2);
        await Assert.That(events[0].GetProperty("userInterest").GetProperty("isFollowing").GetBoolean()).IsTrue();
        // A failed fetch keeps the list's copy.
        await Assert.That(events[1].GetProperty("title").GetString()).IsEqualTo("Two");
    }

    [Test]
    public async Task Language_options_come_from_the_config()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("GET", "config", """{"constants":{"LANGUAGE":{"SPOKEN_LANGUAGE_OPTIONS":{"eng":"English","jpn":"日本語"}}}}""");

        var options = await app.GetJsonAsync(app.AccountPath("languages"));

        await Assert.That(options.GetProperty("jpn").GetString()).IsEqualTo("日本語");
    }

    [Test]
    public async Task Create_group_sends_the_original_body_without_empty_images()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", "groups/roleTemplates", """{"default":{"name":"Default"},"managedFree":{"name":"Free"}}""")
            .Json("POST", "groups", """{"id":"grp_new","name":"New"}""");

        var templates = await app.GetJsonAsync(app.AccountPath("groups/role-templates"));
        await Assert.That(templates.GetProperty("managedFree").GetProperty("name").GetString()).IsEqualTo("Free");

        var response = await app.Api.PostAsJsonAsync(app.AccountPath("groups"), new { name = "New", shortCode = "NEW1", description = "Hi", joinState = "open", bannerId = "", iconId = "file_icon", privacy = "default", roleTemplate = "managedFree" });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies["POST groups"]).IsEqualTo("""{"name":"New","shortCode":"NEW1","description":"Hi","joinState":"open","iconId":"file_icon","privacy":"default","roleTemplate":"managedFree"}""");
    }

    [Test]
    public async Task Edit_group_sends_the_id_and_the_original_fields()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("PUT", $"groups/{Group}", $$"""{"id":"{{Group}}","name":"Edited"}""");

        var response = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), new { name = "Edited", shortCode = "EDIT", description = "", joinState = "request", bannerId = "file_banner", languages = new[] { "eng", "jpn" }, rules = "Be nice", links = new[] { "https://example.com" }, allowGroupJoinPrompt = false });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}"]).IsEqualTo($$"""{"id":"{{Group}}","name":"Edited","shortCode":"EDIT","description":"","joinState":"request","bannerId":"file_banner","languages":["eng","jpn"],"rules":"Be nice","links":["https://example.com"],"allowGroupJoinPrompt":false}""");
    }

    [Test]
    public async Task Edit_group_refuses_a_bad_short_code_without_calling_VRChat()
    {
        await using var app = await StartAsync();

        var response = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), new { name = "Edited", shortCode = "bad", joinState = "open" });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(app.Vrchat.Bodies.ContainsKey($"PUT groups/{Group}")).IsFalse();
    }

    // Upstream 0eff8ee2: links and languages are held to the config's MAX_LINKS and MAX_LANGUAGES,
    // three when it has none. Only an edit past three reads the config.
    [Test]
    public async Task Edit_group_reads_the_config_only_for_more_than_three_links_or_languages()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("PUT", $"groups/{Group}", $$"""{"id":"{{Group}}","name":"Edited"}""")
            .Json("GET", "config", """{"constants":{"GROUPS":{"MAX_LINKS":5}}}""");
        object Edit(int links, int languages) => new
        {
            name = "Edited", shortCode = "EDIT", joinState = "open",
            links = Enumerable.Range(0, links).Select(i => $"https://example.com/{i}").ToArray(),
            languages = new[] { "eng", "jpn", "kor", "fra" }.Take(languages).ToArray(),
        };

        var ordinary = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), Edit(3, 3));
        await Assert.That(ordinary.StatusCode).IsEqualTo(HttpStatusCode.OK);
        app.Vrchat.AssertNotCalled("GET", "config");

        var allowed = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), Edit(5, 3));
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.CountOf("GET", "config")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("PUT", $"groups/{Group}")).IsEqualTo(2);

        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), Edit(6, 3)))).IsEqualTo((HttpStatusCode.BadRequest, "Group.OverLimits"));
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}"), Edit(1, 4)))).IsEqualTo((HttpStatusCode.BadRequest, "Group.OverLimits"));
        await Assert.That(app.Vrchat.CountOf("PUT", $"groups/{Group}")).IsEqualTo(2);
    }

    // Upstream 8ed59151 and 8895f06b: Edit Group uploads the nameplate banner as the original's
    // uploadImage request, the anchor as a form field and then the picture, and answers with the
    // group's new nameplate.
    [Test]
    public async Task The_nameplate_banner_is_uploaded_with_its_anchor()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("POST", $"groups/{Group}/nameplate/image", """{"nameplateAnchor":"anchored","nameplateId":"file_np","nameplateUrl":"https://api.vrchat.cloud/api/1/file/file_np/1/file"}""");
        var form = new MultipartFormDataContent();
        var image = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "file", "blob");
        form.Add(new StringContent("anchored"), "nameplateAnchor");

        var response = await app.Api.PostAsync(app.AccountPath($"groups/{Group}/nameplate"), form);

        await VrcxScenario.EnsureSuccessAsync(response, "nameplate upload");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(json.GetProperty("nameplateId").GetString()).IsEqualTo("file_np");
        await Assert.That(json.GetProperty("nameplateUrl").GetString()).IsEqualTo("https://api.vrchat.cloud/api/1/file/file_np/1/file");
        await Assert.That(json.GetProperty("nameplateAnchor").GetString()).IsEqualTo("anchored");
        var body = app.Vrchat.Bodies[$"POST groups/{Group}/nameplate/image"];
        var anchor = body.IndexOf("name=nameplateAnchor", StringComparison.Ordinal);
        await Assert.That(anchor).IsGreaterThan(-1);
        await Assert.That(body.IndexOf("filename=blob", StringComparison.Ordinal)).IsGreaterThan(anchor);
    }

    [Test]
    public async Task A_nameplate_with_an_unknown_anchor_is_refused_without_calling_VRChat()
    {
        await using var app = await StartAsync();
        var form = new MultipartFormDataContent();
        var image = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "file", "blob");
        form.Add(new StringContent("stretched"), "nameplateAnchor");

        var response = await app.Api.PostAsync(app.AccountPath($"groups/{Group}/nameplate"), form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        app.Vrchat.AssertNotCalled("POST", $"groups/{Group}/nameplate/image");
    }

    [Test]
    public async Task Posts_are_created_edited_and_deleted_with_the_original_bodies()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("POST", $"groups/{Group}/posts", $$"""{"id":"gpos_1","groupId":"{{Group}}","title":"Hi","text":"Body"}""")
            .Json("PUT", $"groups/{Group}/posts/gpos_1", $$"""{"id":"gpos_1","groupId":"{{Group}}","title":"Hi","text":"Edited"}""")
            .Json("DELETE", $"groups/{Group}/posts/gpos_1", """{"success":{"message":"ok"}}""");

        var created = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/posts"), new { title = "Hi", text = "Body", roleIds = new[] { "grol_1" }, visibility = "group", sendNotification = true, imageId = (string?)null });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/posts"]).IsEqualTo($$"""{"groupId":"{{Group}}","title":"Hi","text":"Body","roleIds":["grol_1"],"visibility":"group","sendNotification":true,"imageId":null}""");

        var edited = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/posts/gpos_1"), new { title = "Hi", text = "Edited", roleIds = Array.Empty<string>(), visibility = "public", imageId = "file_1" });
        await Assert.That(edited.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/posts/gpos_1"]).IsEqualTo($$"""{"groupId":"{{Group}}","postId":"gpos_1","title":"Hi","text":"Edited","roleIds":[],"visibility":"public","imageId":"file_1"}""");

        var deleted = await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/posts/gpos_1"));
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.CountOf("DELETE", $"groups/{Group}/posts/gpos_1")).IsEqualTo(1);
    }

    // The post dialog's "send notification" switch was never sent, so members were not told of a post. Off is sent as off too.
    [Test, Regressions.Pr(895)]
    public async Task Pr_895_a_group_post_says_to_vrchat_whether_to_notify_the_members()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("POST", $"groups/{Group}/posts", $$"""{"id":"gpos_2","groupId":"{{Group}}","title":"Quiet","text":"Body"}""");

        var quiet = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/posts"), new { title = "Quiet", text = "Body", roleIds = Array.Empty<string>(), visibility = "public", sendNotification = false, imageId = (string?)null });
        await Assert.That(quiet.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/posts"]).Contains("\"sendNotification\":false");

        var loud = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/posts"), new { title = "Loud", text = "Body", roleIds = Array.Empty<string>(), visibility = "public", sendNotification = true, imageId = (string?)null });
        await Assert.That(loud.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/posts"]).Contains("\"sendNotification\":true");
    }

    [Test]
    public async Task Transfer_checks_the_target_then_sends_the_request()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", $"groups/{Group}/transfer?transferTargetId=usr_target", """{"requirements":{"hasVRCPlus":false,"targetIsGroupMember":true}}""")
            .Json("POST", $"groups/{Group}/transfer", """{"success":{"message":"ok"}}""");

        var check = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/transfer?transferTargetId=usr_target"));
        await Assert.That(check.GetProperty("requirements").GetProperty("hasVRCPlus").GetBoolean()).IsFalse();

        var response = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/transfer"), new { transferTargetId = "usr_target" });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/transfer"]).IsEqualTo("""{"transferTargetId":"usr_target"}""");
    }

    // An owner who had asked someone to take the group over could not take that back from VRCX. The
    // group says who the pending transfer is for, and cancelling it is one DELETE.
    [Test, Regressions.Pr(1963)]
    public async Task Pr_1963_A_pending_transfer_shows_on_the_group_and_can_be_cancelled()
    {
        await using var app = await StartAsync();
        app.Vrchat.Group(Group, "Dialog", g => g.Set("ownerId", "usr_me").Set("transferTargetId", "usr_target"));
        app.Vrchat.Json("GET", $"users/usr_me/instances/groups/{Group}", """{"instances":[]}""");

        var before = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/details"));
        await Assert.That(before.GetProperty("group").GetProperty("transferTargetId").GetString()).IsEqualTo("usr_target");

        var response = await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/transfer"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var call = app.Vrchat.AssertCalled("DELETE", $"groups/{Group}/transfer");
        await Assert.That(call.Body ?? "").IsEqualTo("");
        await Assert.That(app.Vrchat.CountOf("DELETE", $"groups/{Group}/transfer")).IsEqualTo(1);
        var after = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/details"));
        await Assert.That(after.GetProperty("group").TryGetProperty("transferTargetId", out var target) && target.ValueKind == System.Text.Json.JsonValueKind.String).IsFalse();
    }

    [Test, Regressions.Issue(1247)]
    public async Task Issue_1247_roles_send_only_the_fields_the_role_lets_you_change()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", $"groups/{Group}/permissions", """[{"name":"group-roles-manage","displayName":"Manage Roles","isManagementPermission":true,"allowedToAdd":true}]""")
            .Json("POST", $"groups/{Group}/roles", """{"id":"grol_new","name":"Helpers","order":3}""")
            .Json("PUT", $"groups/{Group}/roles/grol_default", """[{"id":"grol_default","order":0}]""")
            .Json("PUT", $"groups/{Group}/roles/grol_2", """[{"id":"grol_2","order":1}]""")
            .Json("DELETE", $"groups/{Group}/roles/grol_new", """[]""");

        var list = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/permissions"));
        await Assert.That(list[0].GetProperty("name").GetString()).IsEqualTo("group-roles-manage");

        var created = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/roles"), new { name = "Helpers", description = "Help", requiresTwoFactor = false, isSelfAssignable = true, isAddedOnJoin = false, requiresPurchase = false, permissions = new[] { "group-roles-manage" } });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/roles"]).IsEqualTo("""{"name":"Helpers","description":"Help","requiresTwoFactor":false,"isSelfAssignable":true,"isAddedOnJoin":false,"requiresPurchase":false,"permissions":["group-roles-manage"]}""");

        // A default role keeps its details and flags; only its permissions go.
        var defaultRole = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/roles/grol_default"), new { permissions = new[] { "group-instance-join" } });
        await Assert.That(defaultRole.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/roles/grol_default"]).IsEqualTo("""{"permissions":["group-instance-join"]}""");

        var reorder = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/roles/grol_2"), new { order = 1 });
        await Assert.That(reorder.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/roles/grol_2"]).IsEqualTo("""{"order":1}""");

        var deleted = await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/roles/grol_new"));
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.CountOf("DELETE", $"groups/{Group}/roles/grol_new")).IsEqualTo(1);
    }

    [Test]
    public async Task Events_are_created_as_a_series_edited_and_deleted_with_the_original_bodies()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("POST", $"calendar/{Group}/event", """{"id":"cal_new"}""")
            .Json("PUT", $"calendar/{Group}/cal_new/event", """{"id":"cal_new"}""")
            .Json("GET", $"calendar/{Group}/cal_new", """{"id":"cal_new","title":"Meetup","tags":["a"]}""")
            .Json("DELETE", $"calendar/{Group}/cal_new", """{"success":{"message":"ok"}}""");

        var created = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/calendar"), new
        {
            startsAt = "2026-12-01T18:00:00.000Z",
            endsAt = "2026-12-01T20:00:00.000Z",
            title = " Meetup ",
            accessType = "group",
            description = "Come",
            category = "hangout",
            tags = new[] { "a" },
            imageId = (string?)null,
            roleIds = Array.Empty<string>(),
            platforms = new[] { "android" },
            languages = new[] { "eng" },
            sendCreationNotification = true,
            hostEarlyJoinMinutes = 60,
            guestEarlyJoinMinutes = 5,
            closeInstanceAfterEndMinutes = 5,
            recurrence = new { frequency = "weekly", interval = 1, timezone = "Europe/Oslo", daysOfWeek = new[] { "SA" }, end = new { type = "afterOccurrences", count = 3 } },
        });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST calendar/{Group}/event"]).IsEqualTo("""{"startsAt":"2026-12-01T18:00:00.000Z","endsAt":"2026-12-01T20:00:00.000Z","title":"Meetup","accessType":"group","description":"Come","category":"hangout","tags":["a"],"imageId":null,"roleIds":[],"platforms":["android"],"languages":["eng"],"sendCreationNotification":true,"hostEarlyJoinMinutes":60,"guestEarlyJoinMinutes":5,"closeInstanceAfterEndMinutes":5,"groupId":"grp_dialog","occurrenceKind":"series","recurrence":{"frequency":"weekly","interval":1,"timezone":"Europe/Oslo","daysOfWeek":["SA"],"end":{"type":"afterOccurrences","count":3}}}""");

        var edited = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/calendar/cal_new"), new
        {
            startsAt = "2026-12-01T18:00:00.000Z",
            endsAt = "2026-12-01T21:00:00.000Z",
            title = "Meetup",
            accessType = "public",
            description = "Come",
            category = "hangout",
            imageId = "file_1",
            hostEarlyJoinMinutes = 60,
            guestEarlyJoinMinutes = 5,
            closeInstanceAfterEndMinutes = 5,
        });
        await Assert.That(edited.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT calendar/{Group}/cal_new/event"]).IsEqualTo($$"""{"startsAt":"2026-12-01T18:00:00.000Z","endsAt":"2026-12-01T21:00:00.000Z","title":"Meetup","accessType":"public","description":"Come","category":"hangout","tags":[],"imageId":"file_1","roleIds":[],"platforms":[],"languages":[],"sendCreationNotification":false,"hostEarlyJoinMinutes":60,"guestEarlyJoinMinutes":5,"closeInstanceAfterEndMinutes":5,"groupId":"{{Group}}","eventId":"cal_new"}""");

        var one = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/calendar/cal_new"));
        await Assert.That(one.GetProperty("tags")[0].GetString()).IsEqualTo("a");

        var deleted = await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/calendar/cal_new"));
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.CountOf("DELETE", $"calendar/{Group}/cal_new")).IsEqualTo(1);
    }

    [Test]
    public async Task An_event_that_ends_before_it_starts_never_reaches_VRChat()
    {
        await using var app = await StartAsync();

        var response = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/calendar"), new { startsAt = "2026-12-01T20:00:00Z", endsAt = "2026-12-01T18:00:00Z", title = "x", accessType = "group", description = "y", category = "other" });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(app.Vrchat.CountOf("POST", $"calendar/{Group}/event")).IsEqualTo(0);
    }

    [Test, Regressions.Issue(1247)]
    public async Task Issue_1247_galleries_and_their_images_send_the_original_bodies()
    {
        await using var app = await StartAsync();
        app.Vrchat
            .Json("GET", $"groups/{Group}/galleries/ggal_1?n=100&offset=100", """[{"id":"ggi_1","groupId":"grp_dialog","galleryId":"ggal_1"}]""")
            .Json("POST", $"groups/{Group}/galleries", """{"id":"ggal_2","name":"Pics"}""")
            .Json("PUT", $"groups/{Group}/galleries/ggal_2", """{"id":"ggal_2","name":"Pics"}""")
            .Json("POST", $"groups/{Group}/galleries/ggal_2/images", """{"id":"ggi_2","approved":false}""")
            .Json("DELETE", $"groups/{Group}/galleries/ggal_2/images/ggi_2", """{"success":{"message":"ok"}}""")
            .Json("DELETE", $"groups/{Group}/galleries/ggal_2", """{"success":{"message":"ok"}}""");

        var page = await app.GetJsonAsync(app.AccountPath($"groups/{Group}/galleries/ggal_1?n=100&offset=100"));
        await Assert.That(page[0].GetProperty("id").GetString()).IsEqualTo("ggi_1");

        var created = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/galleries"), new { name = " Pics ", description = "", membersOnly = true });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/galleries"]).IsEqualTo("""{"name":"Pics","description":"","membersOnly":true}""");

        var edited = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/galleries/ggal_2"), new { name = "Pics", description = "Ours", membersOnly = false });
        await Assert.That(edited.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/galleries/ggal_2"]).IsEqualTo("""{"name":"Pics","description":"Ours","membersOnly":false}""");

        var added = await app.Api.PostAsJsonAsync(app.AccountPath($"groups/{Group}/galleries/ggal_2/images"), new { fileId = "file_9" });
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"POST groups/{Group}/galleries/ggal_2/images"]).IsEqualTo("""{"fileId":"file_9"}""");

        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/galleries/ggal_2/images/ggi_2"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"groups/{Group}/galleries/ggal_2"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.CountOf("DELETE", $"groups/{Group}/galleries/ggal_2")).IsEqualTo(1);
    }

    [Test]
    public async Task The_store_tab_asks_for_hydrated_listings()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("GET", "economy/store?storeId=store_1&hydrateListings=true&hydrateContext=false", """{"id":"store_1","listings":[{"id":"prod_1","displayName":"Sub","priceTokens":1200}]}""");

        var store = await app.GetJsonAsync(app.AccountPath("stores/store_1"));

        await Assert.That(store.GetProperty("listings")[0].GetProperty("priceTokens").GetInt32()).IsEqualTo(1200);
    }

    [Test]
    public async Task Subscriptions_and_visibility_send_only_the_field_changed()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("PUT", $"groups/{Group}/members/usr_me", $$"""{"id":"gmem_1","groupId":"{{Group}}","userId":"usr_me"}""");

        var events = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/members/usr_me"), new { isSubscribedToEventAnnouncements = false });
        await Assert.That(events.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/members/usr_me"]).IsEqualTo("""{"isSubscribedToEventAnnouncements":false}""");

        var visibility = await app.Api.PutAsJsonAsync(app.AccountPath($"groups/{Group}/members/usr_me"), new { visibility = "friends" });
        await Assert.That(visibility.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies[$"PUT groups/{Group}/members/usr_me"]).IsEqualTo("""{"visibility":"friends"}""");
    }

    // Creating a public group was refused by VRChat: the form sent "public" for what VRChat calls
    // "default". The two values VRChat knows go through, and the wrong one never reaches it.
    [Test, Regressions.Issue(1933)]
    public async Task Issue_1933_a_public_group_is_created_as_vrchat_names_it()
    {
        await using var app = await StartAsync();
        app.Vrchat.Json("POST", "groups", """{"id":"grp_public","name":"Open"}""");

        var wrong = await app.Api.PostAsJsonAsync(app.AccountPath("groups"), new { name = "Open", shortCode = "OPEN1", joinState = "open", privacy = "public", roleTemplate = "default" });
        await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        app.Vrchat.AssertNotCalled("POST", "groups");

        var created = await app.Api.PostAsJsonAsync(app.AccountPath("groups"), new { name = "Open", shortCode = "OPEN1", joinState = "open", privacy = "default", roleTemplate = "default" });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Vrchat.Bodies["POST groups"]).Contains("\"privacy\":\"default\"");
    }
}
