using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using static VRCX.API.IntegrationTests.Tests.McpTests;

namespace VRCX.API.IntegrationTests.Tests;

// get_voice_context and get_my_avatars, what a spoken question about right now is answered from:
// only what this account may know, nothing that is not fit to be read out, and no VRChat call.
public sealed class McpAssistantTests
{
    private const string Voice = "get_voice_context";
    private const string Avatars = "get_my_avatars";
    private const string Hub = "wrld_voice_hub";
    private const string Here = Hub + ":7~hidden(usr_voice_owner)~region(eu)~nonce(secret-nonce)";

    private static ScenarioOptions Options(bool local) => new() { EnableMcp = true, Local = local };

    private static Dictionary<string, object?> Ask(string topic, params (string Key, object? Value)[] more)
    {
        var arguments = new Dictionary<string, object?> { ["topic"] = topic };
        foreach (var (key, value) in more) arguments[key] = value;
        return arguments;
    }

    private static bool Has(JsonElement answer, string property) => answer.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null;

    private static List<JsonElement> Items(JsonElement answer, string page) => answer.GetProperty(page).GetProperty("items").EnumerateArray().ToList();

    private static List<string> Ids(JsonElement answer, string page, string id = "userId") => Items(answer, page).Select(i => i.GetProperty(id).GetString()!).ToList();

    private static JsonElement Row(JsonElement answer, string page, string id, string key = "userId") => Items(answer, page).Single(i => i.GetProperty(key).GetString() == id);

    private static async Task AssertNothingPrivateAsync(params JsonElement[] answers)
    {
        foreach (var answer in answers)
            foreach (var secret in new[] { "wrld_", "grp_", "nonce", "~", "owes me", "Nick", "private note", "secret status" })
                await Assert.That(answer.GetRawText()).DoesNotContain(secret);
    }

    private static void Stay(VrcxContext db, string userId, string location, DateTimeOffset from, DateTimeOffset? to) =>
        db.InstanceVisits.Add(new InstanceVisit { UserId = userId, InstanceLocation = location, JoinedAt = from, LeftAt = to, Source = VisitSource.GameLog });

    private static User Person(string id, string name) => new() { Id = id, DisplayName = name, FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };

    private static Instance Room(string location) => new()
    {
        Location = location, WorldId = Hub, InstanceId = location[(Hub.Length + 1)..], InstanceName = "x", Type = InstanceAccessType.Public, FirstSeenAt = DateTimeOffset.UtcNow,
    };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_room_lists_who_is_there_and_whom_the_account_met_before_this_stay(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(Options(local));
        app.Vrchat.World(Hub, "Hub");
        var ann = app.Vrchat.Friend("usr_voice_ann", "Ann");
        await app.LoginAsync();
        var me = app.AccountId!;
        var past = DateTimeOffset.UtcNow.AddDays(-3);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = Hub, Name = "Hub", AuthorName = "Maker", FirstSeenAt = past, UpdatedAt = past });
            db.Users.AddRange(Person("usr_voice_regular", "Regular"), Person("usr_voice_new", "New"), Person("usr_voice_other", "Other Account"));
            db.Instances.AddRange(Room(Here), Room(Hub + ":1"));
            db.UserMemos.Add(new UserMemo { UserId = ann.Id, Memo = "Nick\nowes me a drink", UpdatedAt = past });
            await db.SaveChangesAsync();
            // Twice with the regular, once of it in this very instance; the other account's PC alone saw Ann and the new one.
            Stay(db, me, Hub + ":1", past, past.AddHours(1));
            Stay(db, "usr_voice_regular", Hub + ":1", past, past.AddHours(1));
            Stay(db, me, Here, past.AddDays(1), past.AddDays(1).AddHours(1));
            Stay(db, "usr_voice_regular", Here, past.AddDays(1), past.AddDays(1).AddMinutes(30));
            Stay(db, "usr_voice_other", Hub + ":1", past.AddDays(2), past.AddDays(2).AddHours(1));
            Stay(db, ann.Id, Hub + ":1", past.AddDays(2), past.AddDays(2).AddHours(1));
            Stay(db, "usr_voice_new", Hub + ":1", past.AddDays(2), past.AddDays(2).AddHours(1));
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-voice");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Hub"), GameLog.PlayerJoined("Ann", ann.Id), GameLog.PlayerJoined("Regular", "usr_voice_regular"), GameLog.PlayerJoined("New", "usr_voice_new"),
            // Left and came back within this stay: still not someone met before.
            GameLog.PlayerLeft("New", "usr_voice_new"), GameLog.PlayerJoined("New", "usr_voice_new"));
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        var session = await CallAsync(mcp, Voice, Ask("session"));
        await Assert.That(session.GetProperty("gameStartedAt").GetDateTimeOffset() <= session.GetProperty("observedAt").GetDateTimeOffset()).IsTrue();
        await Assert.That(Has(session, "room")).IsFalse();
        await AssertNothingPrivateAsync(session);
        var world = await CallAsync(mcp, Voice, Ask("world"));
        var people = await CallAsync(mcp, Voice, Ask("people"));
        var met = await CallAsync(mcp, Voice, Ask("people", ("metBeforeOnly", true)));
        var second = await CallAsync(mcp, Voice, Ask("people", ("limit", 1), ("offset", 1)));

        var room = world.GetProperty("room");
        await Assert.That(room.GetProperty("worldName").GetString()).IsEqualTo("Hub");
        await Assert.That(room.GetProperty("instanceType").GetString()).IsEqualTo("Friends+");
        await Assert.That(room.GetProperty("source").GetString()).IsEqualTo("game_log");
        await Assert.That(Has(world, "people")).IsFalse();

        // Friends first, then whom the account met most, and never the account itself.
        await Assert.That(string.Join(",", Ids(people, "people"))).IsEqualTo("usr_voice_ann,usr_voice_regular,usr_voice_new");
        var regular = Row(people, "people", "usr_voice_regular");
        await Assert.That(regular.GetProperty("previousEncounters").GetInt32()).IsEqualTo(2);
        await Assert.That((regular.GetProperty("lastMetAt").GetDateTimeOffset() - past.AddDays(1).AddMinutes(30)).Duration()).IsLessThan(TimeSpan.FromSeconds(1));
        foreach (var never in new[] { "usr_voice_ann", "usr_voice_new" })
        {
            await Assert.That(Row(people, "people", never).GetProperty("metBefore").GetBoolean()).IsFalse().Because(never);
            await Assert.That(Has(Row(people, "people", never), "lastMetAt")).IsFalse().Because(never);
        }
        await Assert.That(people.GetProperty("counts").GetProperty("friends").GetInt32()).IsEqualTo(1);
        await Assert.That(people.GetProperty("counts").GetProperty("metBefore").GetInt32()).IsEqualTo(1);
        await Assert.That(Ids(met, "people")).IsEquivalentTo(["usr_voice_regular"]);

        await Assert.That(Ids(second, "people")).IsEquivalentTo(["usr_voice_regular"]);
        await Assert.That(second.GetProperty("people").GetProperty("total").GetInt32()).IsEqualTo(3);
        await Assert.That(second.GetProperty("people").GetProperty("nextOffset").GetInt32()).IsEqualTo(2);

        await AssertNothingPrivateAsync(world, people, met, second);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task Without_a_running_game_only_friends_are_listed_and_the_answer_says_it_is_partial()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        var hub = app.Vrchat.World(Hub, "Hub");
        var ann = app.Vrchat.Friend("usr_voice_ann", "Ann");
        app.Vrchat.SetMe();
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(ann, Here, hub);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(Person("usr_voice_unseen", "Unseen"));
            // What another account's PC logged in the same room is not this account's to tell.
            Stay(db, "usr_voice_unseen", Here, DateTimeOffset.UtcNow, null);
            Stay(db, app.AccountId!, Here, DateTimeOffset.UtcNow.AddMinutes(-5), null);
            await db.SaveChangesAsync();
        }
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        var people = await CallAsync(mcp, Voice, Ask("people"));

        await Assert.That(people.GetProperty("room").GetProperty("source").GetString()).IsEqualTo("presence");
        await Assert.That(Ids(people, "people")).IsEquivalentTo([ann.Id]);
        await Assert.That(people.GetProperty("caveats").GetRawText()).Contains("others may be here too");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task In_no_instance_there_is_no_room_and_no_made_up_empty_one()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync();

        var people = await CallAsync(mcp, Voice, Ask("people"));

        await Assert.That(Has(people, "room")).IsFalse();
        await Assert.That(Has(people, "people")).IsFalse();
        await Assert.That(people.GetProperty("caveats").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Online_ranks_the_whole_list_before_paging_without_disclosing_history(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(Options(local));
        var friends = new[] { "Amy", "Ben", "Cal", "Dee", "Eli", "Fox", "Vic", "Wes", "Yan", "Zoe" }
            .Select(name => app.Vrchat.Friend("usr_rank_" + name.ToLowerInvariant(), name)).ToArray();
        await app.LoginAsync();
        foreach (var friend in friends) await app.Pipeline.FriendOnlineAsync(friend, "private");
        var me = app.AccountId!;
        var past = DateTimeOffset.UtcNow.AddDays(-3);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = Hub, Name = "Hub", AuthorName = "Maker", FirstSeenAt = past, UpdatedAt = past });
            db.Instances.Add(Room(Here));
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = me, Type = FavoriteType.Friend, GroupName = "Close", TargetId = friends[9].Id, CreatedAt = past });
            await db.SaveChangesAsync();
            foreach (var sender in new[] { me, friends[6].Id })
                db.Notifications.Add(new Notification { Id = "not_" + sender, OwnerUserId = me, Type = "invite", SenderUserId = sender,
                    ReceiverUserId = sender == me ? friends[6].Id : me, CreatedAt = past });
            Stay(db, me, Here, past, past.AddHours(1));
            Stay(db, friends[8].Id, Here, past, past.AddHours(1));
            var old = past.AddDays(-60);
            Stay(db, me, Here, old, old.AddHours(2));
            Stay(db, friends[7].Id, Here, old, old.AddHours(2));
            await db.SaveChangesAsync();
        }
        await using var mcp = await app.ConnectMcpAsync();
        var page = await CallAsync(mcp, Voice, Ask("online", ("limit", 4)));
        await Assert.That(string.Join(",", Ids(page, "friends"))).IsEqualTo("usr_rank_zoe,usr_rank_yan,usr_rank_wes,usr_rank_vic");
        await Assert.That(page.GetProperty("friends").GetProperty("total").GetInt32()).IsEqualTo(10);
        await Assert.That(page.GetRawText()).DoesNotContain("recentHours").And.DoesNotContain("Close");
    }

    [Test]
    public async Task Friends_are_online_joinable_or_located_without_their_location_tags()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        var hub = app.Vrchat.World(Hub, "Hub");
        var cafe = app.Vrchat.World("wrld_voice_cafe", "Café");
        var open = app.Vrchat.Friend("usr_voice_open", "Open Olga", u => u.Status("active", "secret status"));
        var plus = app.Vrchat.Friend("usr_voice_plus", "Plus Per");
        var stranger = app.Vrchat.Friend("usr_voice_guest", "Guest Gary");
        var invite = app.Vrchat.Friend("usr_voice_invite", "Invite Ivy");
        var quiet = app.Vrchat.Friend("usr_voice_quiet", "Quiet Quinn", u => u.Status("ask me"));
        var members = app.Vrchat.Friend("usr_voice_members", "Member Mo");
        var gated = app.Vrchat.Friend("usr_voice_gated", "Gated Gus");
        var hidden = app.Vrchat.Friend("usr_voice_hidden", "Hidden Hal");
        app.Vrchat.Friend("usr_voice_web", "Web Wes", u => u.Active());
        app.Vrchat.Friend("usr_voice_off", "Off Ole");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(open, "wrld_voice_cafe:1~region(eu)", cafe);
        await app.Pipeline.FriendOnlineAsync(plus, "wrld_voice_cafe:2~friends(usr_voice_open)", cafe);
        await app.Pipeline.FriendOnlineAsync(stranger, "wrld_voice_cafe:3~friends(usr_voice_nobody)", cafe);
        // The server knows a private room when the friend is another account logged into it.
        await app.Pipeline.FriendOnlineAsync(invite, "wrld_voice_cafe:4~private(usr_voice_invite)~canRequestInvite", cafe);
        await app.Pipeline.FriendOnlineAsync(quiet, "wrld_voice_cafe:5", cafe);
        await app.Pipeline.FriendOnlineAsync(members, Hub + ":6~group(grp_voice)~groupAccessType(members)", hub);
        await app.Pipeline.FriendOnlineAsync(gated, Hub + ":7~group(grp_voice)~groupAccessType(public)~ageGate", hub);
        await app.Pipeline.FriendOnlineAsync(hidden, "private");
        await using (var db = app.CreateDbContext())
        {
            db.UserMemos.Add(new UserMemo { UserId = open.Id, Memo = "Nickname\nowes me a drink", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        var online = await CallAsync(mcp, Voice, Ask("online"));
        var joinable = await CallAsync(mcp, Voice, Ask("joinable"));
        var byName = await CallAsync(mcp, Voice, Ask("locate", ("name", "open olga")));
        var misheard = await CallAsync(mcp, Voice, Ask("locate", ("name", "Quite Quinn")));
        var ivy = await CallAsync(mcp, Voice, Ask("locate", ("name", "ivy")));
        var byId = await CallAsync(mcp, Voice, Ask("locate", ("name", "usr_voice_off")));
        // The nickname is from the private memo, so it neither finds the friend nor shows.
        var nickname = await CallAsync(mcp, Voice, Ask("locate", ("name", "Nickname")));

        await Assert.That(online.GetProperty("counts").GetProperty("online").GetInt32()).IsEqualTo(8);
        await Assert.That(online.GetProperty("counts").GetProperty("active").GetInt32()).IsEqualTo(1);
        await Assert.That(Ids(online, "friends")).DoesNotContain("usr_voice_web").And.DoesNotContain("usr_voice_off");
        string Joinable(string id) => Row(online, "friends", id).GetProperty("joinable").GetString()!;
        string Place(string id) => Row(online, "friends", id).GetProperty("whereabouts").GetString()!;
        await Assert.That(Joinable(open.Id)).IsEqualTo("likely");
        await Assert.That(Joinable(plus.Id)).IsEqualTo("likely");
        await Assert.That(Joinable(stranger.Id)).IsEqualTo("no");
        await Assert.That(Joinable(members.Id)).IsEqualTo("no");
        await Assert.That(Joinable(gated.Id)).IsEqualTo("uncertain");
        await Assert.That(Row(online, "friends", open.Id).GetProperty("worldName").GetString()).IsEqualTo("Café");
        foreach (var id in new[] { invite.Id, quiet.Id, hidden.Id })
        {
            await Assert.That(Place(id)).IsEqualTo("private").Because(id);
            await Assert.That(Joinable(id)).IsEqualTo("no").Because(id);
            await Assert.That(Has(Row(online, "friends", id), "worldName")).IsFalse().Because(id);
            await Assert.That(Has(Row(online, "friends", id), "instanceType")).IsFalse().Because(id);
        }

        await Assert.That(string.Join(",", Ids(joinable, "friends"))).IsEqualTo("usr_voice_open,usr_voice_plus");
        await Assert.That(byName.GetProperty("matchedOn").GetString()).IsEqualTo("name");
        await Assert.That(Ids(byName, "friends")).IsEquivalentTo([open.Id]);
        await Assert.That(misheard.GetProperty("matchedOn").GetString()).IsEqualTo("similar");
        await Assert.That(Ids(misheard, "friends")).IsEquivalentTo([quiet.Id]);
        await Assert.That(ivy.GetProperty("matchedOn").GetString()).IsEqualTo("part");
        await Assert.That(Items(byId, "friends").Single().GetProperty("whereabouts").GetString()).IsEqualTo("offline");
        await Assert.That(Ids(nickname, "friends")).IsEmpty();

        await AssertNothingPrivateAsync(online, joinable, byName, misheard, ivy, byId, nickname);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task A_friend_in_the_accounts_own_instance_is_here_and_not_joinable()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        var hub = app.Vrchat.World(Hub, "Hub");
        var ann = app.Vrchat.Friend("usr_voice_ann", "Ann");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(ann, Here, hub);
        await using var pc = await app.ConnectDesktopAsync("pc-voice");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Hub"));
        await using var mcp = await app.ConnectMcpAsync();

        var located = await CallAsync(mcp, Voice, Ask("locate", ("name", "Ann")));

        var row = Items(located, "friends").Single();
        await Assert.That(row.GetProperty("whereabouts").GetString()).IsEqualTo("here");
        await Assert.That(row.GetProperty("joinable").GetString()).IsEqualTo("no");
        await Assert.That(row.GetProperty("worldName").GetString()).IsEqualTo("Hub");
    }

    [Test]
    public async Task Arguments_that_do_not_fit_the_topic_are_refused_with_what_to_pass()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync();

        var session = await CallAsync(mcp, Voice, Ask("session"));
        await Assert.That(Has(session, "gameStartedAt")).IsFalse();
        await Assert.That(await CallFailingAsync(mcp, Voice, Ask("weather"))).Contains("world, people, online, joinable, locate or session");
        await Assert.That(await CallFailingAsync(mcp, Voice, Ask("locate"))).Contains("`name` is required");
        await Assert.That(await CallFailingAsync(mcp, Voice, Ask("online", ("name", "Ann")))).Contains("only for the topic locate");
        await Assert.That(await CallFailingAsync(mcp, Voice, Ask("online", ("metBeforeOnly", true)))).Contains("only for the topic people");
        await Assert.That(await CallFailingAsync(mcp, Avatars, new() { ["source"] = "hats" })).Contains("own, recent or favorite");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Avatars_come_once_with_their_sources_and_without_the_ones_that_cannot_be_worn(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(Options(local));
        app.Vrchat.SetMe();
        await app.LoginAsync();
        var me = app.AccountId!;
        var now = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            Avatar Add(string id, string name, string? author, string status, string? authorName = null)
            {
                var avatar = new Avatar { Id = id, Name = name, AuthorId = author, AuthorName = authorName, ReleaseStatus = status, FirstSeenAt = now, UpdatedAt = now };
                db.Avatars.Add(avatar);
                return avatar;
            }
            db.Users.AddRange(Person("usr_voice_maker", "Maker"), Person("usr_voice_second", "Second"));
            db.Accounts.Add(new Account { UserId = "usr_voice_second", LoggedInAt = now });
            Add("avtr_voice_worn", "Fox", "usr_voice_maker", "public", "Maker");
            Add("avtr_voice_own", "Own Wolf", me, "private");
            Add("avtr_voice_deleted", "Deleted Wolf", me, "hidden");
            Add("avtr_voice_locked", "Locked", "usr_voice_maker", "private");
            Add("avtr_voice_stub", "avtr_voice_stub", null, "public");
            Add("avtr_voice_local", "Local Cat", "usr_voice_maker", "public");
            Add("avtr_voice_cleared", "Cleared", "usr_voice_maker", "public");
            Add("avtr_voice_theirs", "Their Upload", "usr_voice_second", "public");
            Add("avtr_voice_their_favorite", "Their Favorite", "usr_voice_maker", "public");
            await db.SaveChangesAsync();
            void Worn(string owner, string id, DateTimeOffset at) => db.AvatarUsages.Add(new AvatarUsage { OwnerUserId = owner, AvatarId = id, LastUsedAt = at });
            void Local(string owner, string id) =>
                db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = owner, Type = FavoriteType.Avatar, GroupName = "Saved", TargetId = id, CreatedAt = now });
            Worn(me, "avtr_voice_worn", now.AddHours(-1));
            Worn(me, "avtr_voice_cleared", now.AddDays(-9));
            Worn("usr_voice_second", "avtr_voice_theirs", now);
            Local(me, "avtr_voice_worn");
            Local(me, "avtr_voice_local");
            Local(me, "avtr_voice_locked");
            Local(me, "avtr_voice_stub");
            Local("usr_voice_second", "avtr_voice_their_favorite");
            db.Favorites.Add(new Favorite { Id = "fvrt_voice", OwnerUserId = me, Type = FavoriteType.Avatar, TargetId = "avtr_voice_worn", GroupName = "avatars1", FirstSeenAt = now });
            var account = db.Accounts.Single(a => a.UserId == me);
            account.CurrentAvatarId = "avtr_voice_own";
            account.AvatarHistoryClearedAt = now.AddDays(-2);
            await db.SaveChangesAsync();
        }
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        Dictionary<string, object?> Mine(params (string Key, object? Value)[] more)
        {
            var arguments = more.ToDictionary(m => m.Key, m => m.Value);
            arguments["account"] = me;
            return arguments;
        }
        var all = await CallAsync(mcp, Avatars, Mine());
        var favorites = await CallAsync(mcp, Avatars, Mine(("source", "favorite")));
        var named = await CallAsync(mcp, Avatars, Mine(("name", "wolf")));
        var next = await CallAsync(mcp, Avatars, Mine(("limit", 1), ("offset", 1)));
        var other = await CallAsync(mcp, Avatars, new() { ["account"] = "usr_voice_second" });

        await Assert.That(all.GetProperty("current").GetProperty("name").GetString()).IsEqualTo("Own Wolf");
        // Worn now, then the last worn, then by name.
        await Assert.That(string.Join(",", Ids(all, "avatars", "avatarId"))).IsEqualTo("avtr_voice_own,avtr_voice_worn,avtr_voice_local");
        var fox = Row(all, "avatars", "avtr_voice_worn", "avatarId");
        await Assert.That(fox.GetProperty("sources").EnumerateArray().Select(s => s.GetString()!).ToList()).IsEquivalentTo(["recent", "favorite", "local_favorite"]);
        await Assert.That(fox.GetProperty("authorName").GetString()).IsEqualTo("Maker");
        await Assert.That(Has(Row(all, "avatars", "avtr_voice_local", "avatarId"), "lastWornAt")).IsFalse();
        await Assert.That(Ids(favorites, "avatars", "avatarId")).IsEquivalentTo(["avtr_voice_worn", "avtr_voice_local"]);
        await Assert.That(Ids(named, "avatars", "avatarId")).IsEquivalentTo(["avtr_voice_own"]);
        await Assert.That(named.GetProperty("matchedOn").GetString()).IsEqualTo("part");
        await Assert.That(Ids(next, "avatars", "avatarId")).IsEquivalentTo(["avtr_voice_worn"]);
        await Assert.That(next.GetProperty("avatars").GetProperty("nextOffset").GetInt32()).IsEqualTo(2);

        await Assert.That(Ids(other, "avatars", "avatarId").Order(StringComparer.Ordinal).ToList()).IsEquivalentTo(["avtr_voice_their_favorite", "avtr_voice_theirs"]);
        await Assert.That(Has(other, "current")).IsFalse();
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }
}
