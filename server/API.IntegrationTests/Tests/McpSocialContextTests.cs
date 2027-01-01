using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using static VRCX.API.IntegrationTests.Tests.McpTests;
using static VRCX.API.IntegrationTests.Tests.SocialAggregatesTests;

namespace VRCX.API.IntegrationTests.Tests;

// get_social_context, the assistants' view of the social aggregates: the six answers a voice
// question about the past needs, only about people the account knows itself, and without anything
// the server holds for another account or that is not fit to be read out.
public sealed class McpSocialContextTests
{
    private const string Tool = "get_social_context";
    private const string Period = "2026-01-05T00:00:00Z/2026-01-12T00:00:00Z";
    private const string Location = "wrld_hall:77~private(usr_owner)~nonce(secret-nonce)";

    private static Dictionary<string, object?> Ask(string kind, params (string Key, object? Value)[] more)
    {
        var arguments = new Dictionary<string, object?> { ["kind"] = kind };
        foreach (var (key, value) in more) arguments[key] = value;
        return arguments;
    }

    private static JsonElement Rows(JsonElement answer) => answer.GetProperty("result").GetProperty("rows");

    private static List<string> Ids(JsonElement answer) => Strings(Rows(answer), "userId");

    private static bool Has(JsonElement answer, string property) => answer.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null;

    private static void Invite(VrcxContext db, string id, string owner, string sender, string type, DateTimeOffset at) =>
        db.Notifications.Add(new Notification { Id = id, OwnerUserId = owner, Type = type, Version = 1, SenderUserId = sender, ReceiverUserId = owner, CreatedAt = at, FetchedAt = at });

    /// <summary>
    /// A week of the account, and next to it the one of another account on the same server, with a
    /// friend in common, the same world, and people only the other one met.
    /// </summary>
    private static async Task SeedAsync(VrcxScenario app)
    {
        var me = app.AccountId!;
        await using var db = app.CreateDbContext();
        World(db, "wrld_hall", "Hall");
        db.Instances.Add(new Instance { Location = Location, WorldId = "wrld_hall", InstanceId = "77", InstanceName = "77", Type = InstanceAccessType.Private, FirstSeenAt = Day });
        Friend(db, me, "usr_alice", "Alice", 1);
        Friend(db, me, "usr_bob", "Bob", 2);
        Friend(db, me, "usr_faraway", "Faraway", 3);
        Person(db, "usr_stranger", "Stranger");
        Person(db, "usr_nameless", "");
        Person(db, "usr_kim_a", "Kim");
        Person(db, "usr_kim_b", "Kim");
        Person(db, "usr_other", "Other Account");
        db.Accounts.Add(new Account { UserId = "usr_other", LoggedInAt = Day });
        Person(db, "usr_hidden", "Hidden Harry");
        db.Friendships.Add(new Friendship { OwnerUserId = "usr_other", FriendUserId = "usr_alice", FriendNumber = 1, StartedAt = Day, LastConfirmedAt = Day });
        db.Friendships.Add(new Friendship { OwnerUserId = "usr_other", FriendUserId = "usr_hidden", FriendNumber = 2, StartedAt = Day, LastConfirmedAt = Day });
        db.UserDisplayNameChanges.Add(new UserDisplayNameChange { UserId = "usr_stranger", ChangedAt = Day, PreviousDisplayName = "Formerly Zed", DisplayName = "Stranger" });
        db.UserMemos.Add(new UserMemo { UserId = "usr_alice", Memo = "owes me a drink", UpdatedAt = Day });

        // The week before: two hours with Bob that did not repeat.
        Stay(db, me, "wrld_hall:1", At(-3, 18), At(-3, 20));
        Stay(db, "usr_bob", "wrld_hall:1", At(-3, 18), At(-3, 20));
        // Monday: an hour, with Alice for all of it, the stranger and the nameless one for half.
        Stay(db, me, Location, At(0, 12), At(0, 13));
        Stay(db, "usr_alice", Location, At(0, 12), At(0, 13));
        Stay(db, "usr_stranger", Location, At(0, 12, 30), At(0, 13));
        Stay(db, "usr_nameless", Location, At(0, 12), At(0, 12, 30));
        // Tuesday: two people called Kim.
        Stay(db, me, "wrld_hall:1", At(1, 12), At(1, 13));
        Stay(db, "usr_kim_a", "wrld_hall:1", At(1, 12), At(1, 13));
        Stay(db, "usr_kim_b", "wrld_hall:1", At(1, 12), At(1, 13));
        // Wednesday: the other account with Alice and Harry in the same instance, without this one.
        Stay(db, "usr_other", "wrld_hall:1", At(2, 12), At(2, 18));
        Stay(db, "usr_alice", "wrld_hall:1", At(2, 12), At(2, 18));
        Stay(db, "usr_hidden", "wrld_hall:1", At(2, 12), At(2, 18));

        Invite(db, "not_a1", me, "usr_alice", "invite", At(1, 0));
        Invite(db, "not_a2", me, "usr_alice", "requestInvite", At(1, 1));
        Invite(db, "not_b1", me, "usr_bob", "invite", At(1, 2));
        Invite(db, "not_o1", "usr_other", "usr_hidden", "invite", At(1, 3));
        await db.SaveChangesAsync();
    }

    /// <summary>An assistant with a token of the account's own, so no call names the account although the server holds two.</summary>
    private static async Task<McpClient> ConnectAsync(VrcxScenario app)
    {
        using var response = await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "assistant" });
        response.EnsureSuccessStatusCode();
        var issued = await response.Content.ReadFromJsonAsync<JsonElement>();
        return await app.ConnectMcpAsync(issued.GetProperty("secret").GetString()!);
    }

    private static ScenarioOptions Options(bool local) => new() { EnableMcp = true, Local = local };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Every_kind_answers_from_the_accounts_own_history_and_calls_nothing(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(Options(local));
        await app.LoginAsync();
        await SeedAsync(app);
        await using var mcp = await ConnectAsync(app);
        app.Vrchat.ClearRequests();

        var encounters = await CallAsync(mcp, Tool, Ask("encounters", ("user", "alice")));
        var friends = await CallAsync(mcp, Tool, Ask("encounters", ("audience", "friends"), ("limit", 1)));
        var strangers = await CallAsync(mcp, Tool, Ask("encounters", ("audience", "nonFriends"), ("timeWindow", "2026-01-05")));
        var activity = await CallAsync(mcp, Tool, Ask("activity", ("timeWindow", Period), ("limit", 1)));
        var copresence = await CallAsync(mcp, Tool, Ask("copresence", ("timeWindow", Period), ("audience", "friends")));
        var companions = await CallAsync(mcp, Tool, Ask("companions", ("user", "Alice")));
        var fading = await CallAsync(mcp, Tool, Ask("fading", ("timeWindow", Period)));
        var invites = await CallAsync(mcp, Tool, Ask("invites", ("timeWindow", Period)));
        var invitesOfBob = await CallAsync(mcp, Tool, Ask("invites", ("timeWindow", Period), ("user", "bo")));
        var invitesById = await CallAsync(mcp, Tool, Ask("invites", ("timeWindow", Period), ("user", "usr_bob")));

        await Assert.That(encounters.GetProperty("account").GetProperty("id").GetString()).IsEqualTo(app.AccountId);
        // Monday's hour, not the six on Wednesday that another account's PC logged.
        var alice = Rows(encounters)[0];
        await Assert.That(Rows(encounters).GetArrayLength()).IsEqualTo(1);
        await Assert.That(alice.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(At(0, 13));
        await Assert.That(alice.GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(60));
        await Assert.That(alice.GetProperty("worlds")[0].GetProperty("worldName").GetString()).IsEqualTo("Hall");
        // The newest friend, though strangers were met later.
        await Assert.That(Ids(friends)).IsEquivalentTo(["usr_alice"]);
        await Assert.That(friends.GetProperty("result").GetProperty("truncated").GetBoolean()).IsTrue();
        await Assert.That(friends.GetProperty("result").GetProperty("total").GetInt32()).IsEqualTo(2);
        await Assert.That(Ids(strangers).Order(StringComparer.Ordinal).ToList()).IsEquivalentTo(["usr_nameless", "usr_stranger"]);

        var own = activity.GetProperty("result");
        await Assert.That(own.GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(120));
        await Assert.That(own.GetProperty("totals").GetProperty("activeDays").GetInt32()).IsEqualTo(2);
        await Assert.That(own.GetProperty("topWorlds")[0].GetProperty("worldName").GetString()).IsEqualTo("Hall");
        await Assert.That(own.GetProperty("rows").GetArrayLength()).IsEqualTo(0);

        await Assert.That(Ids(copresence)).IsEquivalentTo(["usr_alice"]);
        await Assert.That(Rows(copresence)[0].GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(60));
        await Assert.That(Ids(companions).Order(StringComparer.Ordinal).ToList()).IsEquivalentTo(["usr_nameless", "usr_stranger"]);
        await Assert.That(companions.GetProperty("resolvedUser").GetProperty("displayName").GetString()).IsEqualTo("Alice");
        await Assert.That(Ids(fading)).IsEquivalentTo(["usr_bob"]);
        await Assert.That(Rows(fading)[0].GetProperty("previousTimeMs").GetInt64()).IsEqualTo(Minutes(120));
        await Assert.That(Rows(fading)[0].GetProperty("timeMs").GetInt64()).IsEqualTo(0);
        await Assert.That(Ids(invites)[0]).IsEqualTo("usr_alice");
        await Assert.That(Ids(invites).Count).IsEqualTo(2);
        await Assert.That(Rows(invites)[0].GetProperty("inviteRequestsReceived").GetInt32()).IsEqualTo(1);
        await Assert.That(Ids(invitesOfBob)).IsEquivalentTo(["usr_bob"]);
        await Assert.That(Ids(invitesById)).IsEquivalentTo(["usr_bob"]);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Someone_only_another_account_knows_is_answered_like_someone_who_does_not_exist(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(Options(local));
        await app.LoginAsync();
        await SeedAsync(app);
        await using var mcp = await ConnectAsync(app);

        foreach (var (known, unknown) in new[] { ("Hidden Harry", "Nobody Atall"), ("usr_hidden", "usr_nobody") })
        {
            var hidden = await CallFailingAsync(mcp, Tool, Ask("companions", ("user", known)));
            var nobody = await CallFailingAsync(mcp, Tool, Ask("companions", ("user", unknown)));
            await Assert.That(hidden.Replace(known, unknown, StringComparison.Ordinal)).IsEqualTo(nobody);
            await Assert.That(Ids(await CallAsync(mcp, Tool, Ask("encounters", ("user", known))))).IsEmpty();
            await Assert.That(Ids(await CallAsync(mcp, Tool, Ask("invites", ("user", known), ("timeWindow", "all"))))).IsEmpty();
        }
        // A name someone had before and a memo are the server's, not this account's.
        await Assert.That(Ids(await CallAsync(mcp, Tool, Ask("encounters", ("user", "Formerly"))))).IsEmpty();
        await CallFailingAsync(mcp, Tool, Ask("companions", ("user", "Formerly Zed")));
        await CallFailingAsync(mcp, Tool, Ask("companions", ("user", "drink")));
        // The full tool still finds the earlier name.
        await using var full = await app.ConnectMcpAsync();
        var recalled = await CallAsync(full, "recall_encounter", new() { ["account"] = app.AccountId, ["name"] = "Formerly" });
        await Assert.That(Ids(recalled)).IsEquivalentTo(["usr_stranger"]);
        // A friend never met in the game is known, with nobody seen beside them.
        var faraway = await CallAsync(mcp, Tool, Ask("companions", ("user", "faraway")));
        await Assert.That(faraway.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_faraway");
        await Assert.That(Ids(faraway)).IsEmpty();
    }

    [Test]
    public async Task A_shared_name_answers_with_the_people_the_account_met_and_an_id_settles_it()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await SeedAsync(app);
        await using (var db = app.CreateDbContext())
        {
            // A third Kim whom only the other account met.
            Person(db, "usr_kim_hidden", "Kim");
            Stay(db, "usr_kim_hidden", "wrld_hall:1", At(2, 12), At(2, 18));
            await db.SaveChangesAsync();
        }
        await using var mcp = await ConnectAsync(app);

        var unclear = await CallAsync(mcp, Tool, Ask("companions", ("user", "kim")));
        var settled = await CallAsync(mcp, Tool, Ask("companions", ("user", "usr_kim_b")));

        var candidates = unclear.GetProperty("needsDisambiguation").GetProperty("candidates");
        await Assert.That(Strings(candidates, "userId")).IsEquivalentTo(["usr_kim_a", "usr_kim_b"]);
        await Assert.That(candidates[0].GetProperty("encounterCount").GetInt32()).IsEqualTo(1);
        await Assert.That(candidates[0].GetProperty("matchedOn").GetString()).IsEqualTo("name");
        await Assert.That(Has(unclear, "result")).IsFalse();
        await Assert.That(Ids(settled)).IsEquivalentTo(["usr_kim_a"]);
        await Assert.That(Has(settled, "needsDisambiguation")).IsFalse();
    }

    [Test]
    public async Task No_answer_holds_a_location_a_world_id_a_memo_or_an_id_for_a_name()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await SeedAsync(app);
        await using var mcp = await ConnectAsync(app);

        foreach (var arguments in new[]
                 {
                     Ask("encounters"), Ask("activity", ("timeWindow", "all")), Ask("copresence", ("timeWindow", "all")), Ask("companions", ("user", "Alice")),
                     Ask("fading", ("timeWindow", Period)), Ask("invites", ("timeWindow", "all")),
                 })
        {
            var text = JsonSerializer.Serialize(await CallAsync(mcp, Tool, arguments));
            foreach (var secret in new[] { "wrld_", "nonce", "private(", "usr_owner", "usr_hidden", "Harry", "usr_other", "drink", "Zed" })
                await Assert.That(text).DoesNotContain(secret).Because((string)arguments["kind"]!);
        }
        var everyone = await CallAsync(mcp, Tool, Ask("encounters"));
        var nameless = Rows(everyone).EnumerateArray().Single(r => r.GetProperty("userId").GetString() == "usr_nameless");
        await Assert.That(Has(nameless, "displayName")).IsFalse();
    }

    [Test]
    public async Task Bad_arguments_fail_with_what_to_pass_and_the_period_follows_the_offset()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await using var mcp = await ConnectAsync(app);

        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("gossip"))).Contains("encounters, activity");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("companions"))).Contains("needs `user`");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("fading", ("user", "Alice")))).Contains("encounters");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("invites", ("audience", "friends")))).Contains("audience");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("encounters", ("audience", "enemies")))).Contains("nonFriends");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("encounters", ("user", new string('a', 201))))).Contains("200");
        await Assert.That(await CallFailingAsync(mcp, Tool, Ask("activity", ("timeWindow", "whenever")))).Contains("whenever");

        var october = await CallAsync(mcp, Tool, Ask("activity", ("timeWindow", "2026-10"), ("utcOffsetMinutes", 120)));
        var window = october.GetProperty("result").GetProperty("window");
        await Assert.That(window.GetProperty("from").GetDateTimeOffset()).IsEqualTo(new DateTimeOffset(2026, 9, 30, 22, 0, 0, TimeSpan.Zero));

        var tool = (await mcp.ListToolsAsync()).Single(t => t.Name == Tool).ProtocolTool;
        var inputs = tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        await Assert.That(inputs).IsEquivalentTo(["account", "audience", "kind", "limit", "timeWindow", "user", "utcOffsetMinutes"]);
    }

    [Test]
    public async Task Each_kind_takes_a_bounded_number_of_queries_however_many_people_there_are()
    {
        await using var app = await VrcxScenario.StartAsync(Options(false));
        await app.LoginAsync();
        await SeedAsync(app);
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < 250; i++)
            {
                Person(db, $"usr_crowd{i:D3}", $"Crowd {i}");
                Stay(db, $"usr_crowd{i:D3}", Location, At(0, 12), At(0, 12, 30));
            }
            await db.SaveChangesAsync();
        }
        // The full token, which costs no read of its own.
        await using var mcp = await app.ConnectMcpAsync();

        // The accounts (two reads), the statements of the aggregate and the coverage the caveats quote. For
        // companions also the name: two reads for the whole name, two for a part, and the shown name.
        foreach (var (arguments, max) in new[]
                 {
                     (Ask("encounters", ("limit", 200)), 4), (Ask("activity", ("timeWindow", Period)), 6), (Ask("copresence", ("timeWindow", Period), ("limit", 200)), 4),
                     (Ask("companions", ("user", "ali"), ("limit", 200)), 9), (Ask("companions", ("user", "crowd")), 6), (Ask("fading", ("timeWindow", Period)), 4), (Ask("invites", ("timeWindow", Period)), 3),
                 })
        {
            arguments["account"] = app.AccountId;
            var trips = await app.Sql.CountAsync(async () => await CallAsync(mcp, Tool, arguments));
            await Assert.That(trips).IsLessThanOrEqualTo(max).Because($"{arguments["kind"]}: {app.Sql.Describe()}");
        }
        var crowd = await CallAsync(mcp, Tool, Ask("companions", ("user", "crowd"), ("account", app.AccountId)));
        await Assert.That(crowd.GetProperty("needsDisambiguation").GetProperty("message").GetString()).Contains("more than 10");
    }
}
