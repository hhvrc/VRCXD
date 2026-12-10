using System.Net;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;
using VRCX.Vrchat.Pipeline;

namespace VRCX.Common.Tests;

// The wire layer on its own: JSON leniency, locations, pipeline frames,
// login flows. No database.
public class VrchatClientTests
{
    [Test]
    public async Task Current_user_json_tolerates_empty_timestamps_and_unknown_fields()
    {
        var user = VrchatJson.Deserialize<CurrentUser>("""
        {"id":"usr_me","displayName":"Me","last_login":"","date_joined":"2019-05-04","status":"join me",
         "tags":["system_trust_veteran","language_eng"],"bioLinks":["https://x"],"somethingNew":{"a":1},
         "onlineFriends":["usr_a"],"last_platform":"standalonewindows","presence":{"world":"wrld_1","instance":"123~private(usr_me)"}}
        """)!;

        await Assert.That(user.LastLogin).IsNull();
        await Assert.That(user.DateJoined).IsEqualTo(new DateOnly(2019, 5, 4));
        await Assert.That(user.Status).IsEqualTo("join me");
        await Assert.That(TrustLevel.FromTags(user.Tags)).IsEqualTo(TrustLevel.TrustedUser);
        await Assert.That(user.OnlineFriends).IsEquivalentTo(new[] { "usr_a" });
        await Assert.That(user.Presence!.World).IsEqualTo("wrld_1");
    }

    [Test]
    public async Task Booleans_that_arrive_as_numbers_or_strings_still_read()
    {
        var notification = VrchatJson.Deserialize<NotificationV2>("""
        {"id":"not_1","type":"group.announcement","seen":"false","expiryAfterSeen":3600,"requireSeen":0,"canDelete":true}
        """)!;
        await Assert.That((notification.Seen, notification.ExpiryAfterSeen, notification.RequireSeen, notification.CanDelete)).IsEqualTo((false, true, false, true));
    }

    [Test]
    public async Task Location_tags_parse_every_access_type()
    {
        var friendsPlus = VrchatLocation.Parse("wrld_a:12345~hidden(usr_b)~region(eu)~nonce(abc)");
        await Assert.That((friendsPlus.WorldId, friendsPlus.InstanceName, friendsPlus.AccessType, friendsPlus.OwnerUserId, friendsPlus.Region))
            .IsEqualTo(("wrld_a", "12345", "hidden", "usr_b", "eu"));
        await Assert.That(friendsPlus.InstanceLocation).IsEqualTo("wrld_a:12345~hidden(usr_b)~region(eu)~nonce(abc)");

        var group = VrchatLocation.Parse("wrld_a:99~group(grp_c)~groupAccessType(plus)~region(us)");
        await Assert.That((group.AccessType, group.GroupId, group.GroupAccessType, group.AccessTypeName)).IsEqualTo(("group", "grp_c", "plus", "Group Plus"));

        var invitePlus = VrchatLocation.Parse("wrld_a:1~private(usr_b)~canRequestInvite~region(jp)");
        await Assert.That(invitePlus.AccessTypeName).IsEqualTo("Invite+");

        var withShortName = VrchatLocation.Parse("wrld_a:1~private(usr_b)&shortName=xyz");
        await Assert.That((withShortName.ShortName, withShortName.InstanceId)).IsEqualTo(("xyz", "1~private(usr_b)"));

        await Assert.That(VrchatLocation.Parse("offline").IsOffline).IsTrue();
        await Assert.That(VrchatLocation.Parse("private").IsRealInstance).IsFalse();
        await Assert.That(VrchatLocation.Parse("traveling").IsTraveling).IsTrue();
        await Assert.That(VrchatLocation.Parse("wrld_only").WorldId).IsEqualTo("wrld_only");
        await Assert.That(VrchatLocation.Parse("wrld_only").IsRealInstance).IsFalse();
    }

    [Test]
    public async Task Pipeline_frames_decode_double_encoded_content_and_bare_ids()
    {
        var located = PipelineEvent.Parse("""
        {"type":"friend-location","content":"{\"userId\":\"usr_a\",\"location\":\"wrld_x:1~region(eu)\",\"travelingToLocation\":\"\",\"worldId\":\"wrld_x\",\"canRequestInvite\":true,\"user\":{\"id\":\"usr_a\",\"displayName\":\"A\",\"status\":\"active\",\"tags\":[]}}"}
        """);
        var friend = (FriendEvent)located;
        await Assert.That((friend.UserId, friend.Payload.Location, friend.Payload.User!.DisplayName)).IsEqualTo(("usr_a", "wrld_x:1~region(eu)", "A"));

        var seen = (NotificationIdEvent)PipelineEvent.Parse("""{"type":"see-notification","content":"not_123"}""");
        await Assert.That(seen.NotificationId).IsEqualTo("not_123");

        var objectContent = (FriendEvent)PipelineEvent.Parse("""{"type":"friend-offline","content":{"userId":"usr_a","platform":"web"}}""");
        await Assert.That(objectContent.Payload.Platform).IsEqualTo("web");

        var unknown = PipelineEvent.Parse("""{"type":"made-up-event","content":"{\"x\":1}"}""");
        await Assert.That(unknown).IsTypeOf<UnknownEvent>();

        // A payload that does not fit the model degrades to Unknown instead of throwing.
        var broken = PipelineEvent.Parse("""{"type":"friend-online","content":"{\"nope\":true}"}""");
        await Assert.That(broken).IsTypeOf<UnknownEvent>();
    }

    [Test]
    public async Task Login_without_two_factor_returns_the_user()
    {
        var fake = new FakeVrchat().Json("auth/user", """{"id":"usr_me","displayName":"Me"}""");
        using var client = fake.Client();

        var result = await client.LoginAsync("me", "p@ss word", CancellationToken.None);

        var ok = (LoginResult.LoggedIn)result;
        await Assert.That(ok.User.Id).IsEqualTo("usr_me");
    }

    [Test]
    public async Task Login_with_two_factor_then_verify()
    {
        var authenticated = false;
        var fake = new FakeVrchat()
            .Handle("auth/user", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(authenticated
                    ? """{"id":"usr_me","displayName":"Me"}"""
                    : """{"requiresTwoFactorAuth":["totp","otp"]}"""),
            })
            .Handle("auth/twofactorauth/totp/verify", _ => { authenticated = true; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"verified":true}""") }; });
        using var client = fake.Client();

        var first = await client.LoginAsync("me", "pw", CancellationToken.None);
        await Assert.That(first).IsTypeOf<LoginResult.RequiresTwoFactor>();
        await Assert.That(((LoginResult.RequiresTwoFactor)first).IsEmailOtp).IsFalse();

        await Assert.That(await client.VerifyTwoFactorAsync(TwoFactorMethod.Totp, "123456", CancellationToken.None)).IsTrue();
        var me = await client.GetCurrentUserAsync(CancellationToken.None);
        await Assert.That(me.Id).IsEqualTo("usr_me");
    }

    [Test]
    public async Task Bad_credentials_and_dead_sessions_are_distinguishable()
    {
        var fake = new FakeVrchat()
            .Status("auth/user", HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid Username/Email or Password","status_code":401}}""")
            .Status("users/usr_x", HttpStatusCode.Unauthorized, """{"error":{"message":"Missing Credentials","status_code":401}}""")
            .Status("users/usr_gone", HttpStatusCode.NotFound);
        using var client = fake.Client();

        var login = await client.LoginAsync("me", "wrong", CancellationToken.None);
        await Assert.That(((LoginResult.InvalidCredentials)login).Message).IsEqualTo("Invalid Username/Email or Password");

        var dead = await Assert.ThrowsAsync<VrchatUnauthorizedException>(async () => await client.GetUserAsync("usr_x", CancellationToken.None));
        await Assert.That(dead!.VrchatMessage).IsEqualTo("Missing Credentials");

        await Assert.That(await client.GetUserAsync("usr_gone", CancellationToken.None)).IsNull();
    }

    // GETs and writes build their refused-request exception in one place (cd09b49d): a 401 is the
    // unauthorized one that ends a session, anything else keeps its status, and the path loses its
    // query. A write whose answer is read must answer JSON; one whose answer is not used need not.
    [Test]
    public async Task Gets_and_writes_fail_alike_and_only_a_read_answer_must_be_json()
    {
        var fake = new FakeVrchat()
            .Status("users/usr_me", HttpStatusCode.Unauthorized, """{"error":{"message":"Missing Credentials","status_code":401}}""")
            .Status("user/usr_refused/friendRequest", HttpStatusCode.BadRequest, """{"error":{"message":"nope","status_code":400}}""")
            .Status("user/usr_text/friendRequest", HttpStatusCode.OK, "OK")
            .Status("users/usr_null", HttpStatusCode.OK, "null")
            .Status("profile/usr_me?asSelf=true", HttpStatusCode.InternalServerError, """{"error":{"message":"try again","status_code":500}}""");
        using var client = fake.Client();

        var unauthorized = await Assert.ThrowsAsync<VrchatUnauthorizedException>(async () => await client.UpdateCurrentUserAsync("usr_me", new Dictionary<string, bool> { ["isBoopingEnabled"] = true }, CancellationToken.None));
        await Assert.That((unauthorized!.Method, unauthorized.Path, unauthorized.VrchatMessage)).IsEqualTo(("PUT", "users/usr_me", "Missing Credentials"));

        var refused = await Assert.ThrowsAsync<VrchatApiException>(async () => await client.SendFriendRequestAsync("usr_refused", CancellationToken.None));
        await Assert.That(refused).IsNotTypeOf<VrchatUnauthorizedException>();
        await Assert.That((refused!.StatusCode, refused.Method, refused.VrchatMessage)).IsEqualTo((HttpStatusCode.BadRequest, "POST", "nope"));

        var failedGet = await Assert.ThrowsAsync<VrchatApiException>(async () => await client.GetSelfProfileAsync("usr_me", CancellationToken.None));
        await Assert.That((failedGet!.StatusCode, failedGet.Method, failedGet.Path, failedGet.VrchatMessage)).IsEqualTo((HttpStatusCode.InternalServerError, "GET", "profile/usr_me", "try again"));

        await client.SendFriendRequestAsync("usr_text", CancellationToken.None);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () => await client.UpdateCurrentUserAsync("usr_null", new Dictionary<string, bool> { ["isBoopingEnabled"] = true }, CancellationToken.None));
    }

    [Test]
    public async Task All_friends_pages_both_lists_until_a_short_page()
    {
        static string Page(int from, int count) =>
            "[" + string.Join(",", Enumerable.Range(from, count).Select(i => $$"""{"id":"usr_{{i}}","displayName":"U{{i}}","tags":[]}""")) + "]";
        var fake = new FakeVrchat()
            .Json("auth/user/friends?offline=false&n=100&offset=0", Page(0, 100))
            .Json("auth/user/friends?offline=false&n=100&offset=100", Page(100, 3))
            .Json("auth/user/friends?offline=true&n=100&offset=0", Page(103, 10));
        using var client = fake.Client();

        var friends = await client.GetAllFriendsAsync(CancellationToken.None);

        await Assert.That(friends.Count).IsEqualTo(113);
        await Assert.That(fake.Calls.Count).IsEqualTo(3);
    }

    // A deleted favorite comes back as a placeholder without an author, and a friend VRChat
    // describes in a shape the model does not know: each costs its own row, not the page.
    [Test]
    public async Task A_row_that_does_not_decode_is_left_out_of_its_page()
    {
        var fake = new FakeVrchat()
            .Json("avatars/favorites?n=50&offset=0", """[{"id":"avtr_a","name":"A","authorId":"usr_x"},{"id":"avtr_gone","name":"???"},null]""")
            .Json("auth/user/friends?offline=false&n=100&offset=0", """[{"id":"usr_a","displayName":"A","tags":[]},{"id":"usr_b","displayName":"B","tags":7}]""")
            .Json("auth/user/friends?offline=true&n=100&offset=0", "[]");
        using var client = fake.Client();
        var bad = new List<string>();

        var avatars = await client.GetFavoriteAvatarsAsync(CancellationToken.None);
        var friends = await client.GetAllFriendsAsync(CancellationToken.None, (_, row) => bad.Add(row));

        await Assert.That(avatars.Select(a => a.Id).ToArray()).IsEquivalentTo(new[] { "avtr_a" });
        await Assert.That(friends.Select(f => f.Id).ToArray()).IsEquivalentTo(new[] { "usr_a" });
        await Assert.That(bad.Single()).Contains("usr_b");
    }

    // The lists read until a short page share one loop; these are the requests each makes, as VRChat is sent them.
    [Test]
    public async Task Lists_read_until_a_short_page_ask_for_exactly_these_pages()
    {
        static HttpResponseMessage Rows(HttpRequestMessage request, int size, string prefix, bool wrapped = false)
        {
            var first = request.RequestUri!.Query.Contains("offset=0");
            var rows = "[" + string.Join(",", Enumerable.Range(first ? 0 : size, first ? size : 1).Select(i => $$"""{"id":"{{prefix}}_{{i}}","displayName":"N","name":"N","authorId":"usr_x","type":"world","favoriteId":"wrld_{{i}}"}""")) + "]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(wrapped ? $$"""{"results":{{rows}}}""" : rows, System.Text.Encoding.UTF8, "application/json") };
        }
        var fake = new FakeVrchat()
            .Handle("users/usr_a%2Fb/mutuals/friends", r => Rows(r, 100, "usr"))
            .Handle("avatars/licensed", r => Rows(r, 100, "avtr"))
            .Handle("worlds", r => Rows(r, 50, "wrld"))
            .Handle("favorites", r => Rows(r, 100, "fvrt"))
            .Handle("calendar/featured", r => Rows(r, 100, "cal", wrapped: true))
            .Handle("economy/purchases", r => Rows(r, 50, "prod"));
        using var client = fake.Client();

        await Assert.That((await client.GetAllMutualFriendsAsync("usr_a/b")).Count).IsEqualTo(101);
        await Assert.That((await client.GetLicensedAvatarsAsync()).Count).IsEqualTo(101);
        await Assert.That((await client.GetWorldsByAuthorAsync("usr_a/b", isSelf: false)).Count).IsEqualTo(51);
        await Assert.That((await client.GetWorldsByAuthorAsync("usr_me", isSelf: true)).Count).IsEqualTo(51);
        await Assert.That((await client.GetAllFavoritesAsync()).Count).IsEqualTo(101);
        await Assert.That((await client.GetAllCalendarEventsAsync("calendar/featured", "2026-12-01T00:00:00Z")).Count).IsEqualTo(101);
        await Assert.That((await client.GetAllProductPurchasesAsync("usr_a/b")).Count).IsEqualTo(51);

        await Assert.That(fake.Calls).IsEquivalentTo(new[]
        {
            "GET users/usr_a%2Fb/mutuals/friends?n=100&offset=0",
            "GET users/usr_a%2Fb/mutuals/friends?n=100&offset=100",
            "GET avatars/licensed?n=100&offset=0",
            "GET avatars/licensed?n=100&offset=100",
            "GET worlds?n=50&offset=0&sort=updated&order=descending&userId=usr_a%2Fb&releaseStatus=public",
            "GET worlds?n=50&offset=50&sort=updated&order=descending&userId=usr_a%2Fb&releaseStatus=public",
            "GET worlds?n=50&offset=0&sort=updated&order=descending&userId=usr_me&releaseStatus=all&user=me",
            "GET worlds?n=50&offset=50&sort=updated&order=descending&userId=usr_me&releaseStatus=all&user=me",
            "GET favorites?n=100&offset=0",
            "GET favorites?n=100&offset=100",
            "GET calendar/featured?n=100&offset=0&date=2026-12-01T00%3A00%3A00Z",
            "GET calendar/featured?n=100&offset=100&date=2026-12-01T00%3A00%3A00Z",
            "GET economy/purchases?buyerId=usr_a%2Fb&order=desc&sort=purchaseDate&n=50&offset=0",
            "GET economy/purchases?buyerId=usr_a%2Fb&order=desc&sort=purchaseDate&n=50&offset=50",
        });
    }
}
