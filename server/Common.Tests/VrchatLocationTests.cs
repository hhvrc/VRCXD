using System.Text.Json;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Tests;

// VrchatLocation.Parse against the table the client's parseLocation is held to as well:
// Common/Protos/location-cases.json, whose expected values are what the original's parseLocation
// returns. The project copies the file next to the tests.
public class VrchatLocationTests
{
    private static readonly string TablePath = Path.Combine(AppContext.BaseDirectory, "location-cases.json");

    /// <summary>VRChat's instance type for the original's accessType: the server keeps both.</summary>
    private static string VrchatType(string accessType) => accessType switch
    {
        "invite" or "invite+" => "private",
        "friends+" => "hidden",
        "friends" => "friends",
        "group" => "group",
        _ => "public",
    };

    [Test]
    public async Task Every_case_of_the_shared_table_reads_as_the_originals_parser_reads_it()
    {
        using var table = JsonDocument.Parse(await File.ReadAllTextAsync(TablePath));
        var cases = table.RootElement.GetProperty("cases").EnumerateArray().ToList();
        await Assert.That(cases.Count).IsGreaterThan(50);

        var wrong = new List<string>();
        foreach (var c in cases)
        {
            var name = c.GetProperty("name").GetString()!;
            var expect = c.GetProperty("expect");
            var l = VrchatLocation.Parse(c.GetProperty("tag").GetString());

            void Same(string field, object? actual, object? expected)
            {
                if (!Equals(actual, expected)) wrong.Add($"{name}: {field} is {Show(actual)}, the table says {Show(expected)}");
            }
            string? Text(string field) => expect.GetProperty(field).GetString();
            bool Flag(string field) => expect.GetProperty(field).GetBoolean();

            var instanceId = Text("instanceId")!;
            Same("tag", l.Tag, Text("tag"));
            Same("isOffline", l.IsOffline, Flag("isOffline"));
            Same("isPrivate", l.IsPrivate, Flag("isPrivate"));
            Same("isTraveling", l.IsTraveling, Flag("isTraveling"));
            Same("worldId", l.WorldId, Text("worldId"));
            Same("instanceId", l.InstanceId, instanceId);
            Same("instanceName", l.InstanceName, Text("instanceName"));
            Same("accessType", l.OriginalAccessType, Text("accessType"));
            Same("accessTypeName", l.OriginalAccessTypeName, Text("accessTypeName"));
            Same("accessTypeLabel", l.AccessTypeName, Text("accessTypeLabel"));
            Same("userId", l.OwnerUserId, Text("userId"));
            Same("groupId", l.GroupId, Text("groupId"));
            Same("groupAccessType", l.GroupAccessType, Text("groupAccessType"));
            // The original has "" where the server has null: a region or a short name that is not there.
            Same("region", l.Region ?? "", Text("region"));
            Same("shortName", l.ShortName ?? "", Text("shortName"));
            Same("canRequestInvite", l.CanRequestInvite, Flag("canRequestInvite"));
            Same("strict", l.Strict, Flag("strict"));
            Same("ageGate", l.AgeGate, Flag("ageGate"));
            if (expect.TryGetProperty("nonce", out var nonce)) Same("nonce", l.Nonce, nonce.GetString());

            // The server's IsRealInstance is the original's and an instance row's key besides: a world
            // id and an instance id, both there.
            var keyed = Flag("isRealInstance") && Text("worldId")!.Length > 0 && instanceId.Length > 0;
            Same("isRealInstance", l.IsRealInstance, keyed);
            Same("instanceLocation", l.InstanceLocation, keyed ? $"{Text("worldId")}:{instanceId}" : "");
            // What only the server has: the type as VRChat's API spells it, which an instance row stores.
            Same("the VRChat type", l.AccessType, VrchatType(Text("accessType")!));
        }
        await Assert.That(wrong).IsEmpty();
    }

    private static string Show(object? value) => value is null ? "null" : $"\"{value}\"";

    [Test]
    public async Task The_type_an_instance_row_stores_follows_the_originals_rank()
    {
        static InstanceAccessType Stored(string tag) => VrcxEnums.ParseInstanceAccessType(VrchatLocation.Parse(tag).AccessType);
        await Assert.That(Stored("wrld_a:1~hidden(usr_b)~private(usr_c)")).IsEqualTo(InstanceAccessType.Private);
        await Assert.That(Stored("wrld_a:1~private(usr_c)~hidden(usr_b)")).IsEqualTo(InstanceAccessType.Private);
        await Assert.That(Stored("wrld_a:1~group(grp_a)~hidden(usr_b)")).IsEqualTo(InstanceAccessType.Hidden);
        await Assert.That(Stored("wrld_a:1~hidden(usr_b")).IsEqualTo(InstanceAccessType.Public);
        await Assert.That(VrchatLocation.Parse("wrld_a:1~hidden(usr_b").OwnerUserId).IsNull();
    }

    [Test]
    public async Task The_instance_type_filter_and_the_invite_check_read_the_originals_access_type()
    {
        static string Key(string tag) => AccountAutomation.InstanceTypeKey(VrchatLocation.Parse(tag));
        await Assert.That(Key("wrld_a:1")).IsEqualTo("public");
        await Assert.That(Key("wrld_a:1~private(usr_b)")).IsEqualTo("invite");
        await Assert.That(Key("wrld_a:1~private(usr_b)~canRequestInvite")).IsEqualTo("invite+");
        await Assert.That(Key("wrld_a:1~friends(usr_b)")).IsEqualTo("friends");
        await Assert.That(Key("wrld_a:1~hidden(usr_b)")).IsEqualTo("friends+");
        await Assert.That(Key("wrld_a:1~group(grp_a)~groupAccessType(public)")).IsEqualTo("groupPublic");
        await Assert.That(Key("wrld_a:1~group(grp_a)~groupAccessType(plus)")).IsEqualTo("groupPlus");
        await Assert.That(Key("wrld_a:1~group(grp_a)~groupAccessType(members)")).IsEqualTo("groupOnly");
        await Assert.That(Key("wrld_a:1~group(grp_a)")).IsEqualTo("groupOnly");

        // The original's checkCanInvite: public, group and one's own instance always; invite and
        // friends never; friends+ and invite+ only from inside.
        static bool Can(string tag, string? gameLocation = null) => AccountAutomation.CanInvite(VrchatLocation.Parse(tag), "usr_me", gameLocation, null);
        await Assert.That(Can("wrld_a:1")).IsTrue();
        await Assert.That(Can("wrld_a:1~group(grp_a)~groupAccessType(members)")).IsTrue();
        await Assert.That(Can("wrld_a:1~private(usr_me)")).IsTrue();
        await Assert.That(Can("wrld_a:1~private(usr_b)", "wrld_a:1~private(usr_b)")).IsFalse();
        await Assert.That(Can("wrld_a:1~friends(usr_b)", "wrld_a:1~friends(usr_b)")).IsFalse();
        await Assert.That(Can("wrld_a:1~hidden(usr_b)")).IsFalse();
        await Assert.That(Can("wrld_a:1~hidden(usr_b)", "wrld_a:1~hidden(usr_b)")).IsTrue();
        await Assert.That(Can("wrld_a:1~private(usr_b)~canRequestInvite", "wrld_a:1~private(usr_b)~canRequestInvite")).IsTrue();
    }

    private static PresenceInput Presence(string tag, string? group = null) => new(
        VrchatLocation.Parse(tag), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), "The Black Cat", "https://img/thumb.png",
        40, true, group, 3, false, "active", null, null, 0);

    [Test]
    public async Task Discord_names_every_access_type_as_the_original_does()
    {
        var on = new AccountSettings { DiscordActive = true, DiscordHideInvite = false };
        string State(string tag, string? group = null) => DiscordPresenceService.Build(Presence(tag, group), on, DateTimeOffset.UtcNow).State;
        await Assert.That(State("wrld_a:7")).IsEqualTo("Public #7 (VR)");
        await Assert.That(State("wrld_a:7~private(usr_b)")).IsEqualTo("Invite #7 (VR)");
        await Assert.That(State("wrld_a:7~private(usr_b)~canRequestInvite")).IsEqualTo("Invite+ #7 (VR)");
        await Assert.That(State("wrld_a:7~friends(usr_b)")).IsEqualTo("Friends #7 (VR)");
        await Assert.That(State("wrld_a:7~hidden(usr_b)")).IsEqualTo("Friends+ #7 (VR)");
        await Assert.That(State("wrld_a:7~group(grp_a)~groupAccessType(plus)", "Cats")).IsEqualTo("GroupPlus(Cats) #7 (VR)");
        await Assert.That(State("wrld_a:7~group(grp_a)~groupAccessType(members)")).IsEqualTo("Group #7 (VR)");
    }

    [Test, Issue(920)]
    public async Task Issue_920_members_only_groups_hide_world_party_and_join_details_on_discord()
    {
        var settings = new AccountSettings { DiscordActive = true, DiscordHideInvite = true, DiscordJoinButton = true };
        var now = DateTimeOffset.UtcNow;
        var group = Presence("wrld_a:7~group(grp_a)~groupAccessType(members)", "The Club");
        var hidden = DiscordPresenceService.Build(group, settings, now);
        await Assert.That((hidden.Details, hidden.State, hidden.LargeImageKey)).IsEqualTo(("Private World", "", "vrchat"));
        await Assert.That((hidden.DetailsUrl, hidden.ButtonUrl, hidden.PartyId)).IsEqualTo(("", "", ""));
        await Assert.That((hidden.PartySize, hidden.PartyMax)).IsEqualTo((0u, 0u));

        foreach (var access in new[] { "plus", "public" })
        {
            var visible = DiscordPresenceService.Build(Presence($"wrld_a:7~group(grp_a)~groupAccessType({access})", "The Club"), settings, now);
            await Assert.That(visible.Details).IsEqualTo("The Black Cat");
            await Assert.That(visible.State).Contains("The Club");
            await Assert.That(visible.PartySize).IsEqualTo(3u);
        }
    }

    [Test]
    public async Task Discord_hides_an_invite_instance_when_asked_to()
    {
        var hiding = new AccountSettings { DiscordActive = true, DiscordHideInvite = true };
        foreach (var tag in new[] { "wrld_a:7~private(usr_b)", "wrld_a:7~private(usr_b)~canRequestInvite", "wrld_a:7~group(grp_a)~groupAccessType(members)" })
        {
            var hidden = DiscordPresenceService.Build(Presence(tag), hiding, DateTimeOffset.UtcNow);
            await Assert.That((hidden.Details, hidden.State)).IsEqualTo(("Private World", ""));
        }
        // Friends and friends+ are not what the setting hides.
        foreach (var tag in new[] { "wrld_a:7~friends(usr_b)", "wrld_a:7~hidden(usr_b)" })
            await Assert.That(DiscordPresenceService.Build(Presence(tag), hiding, DateTimeOffset.UtcNow).Details).IsEqualTo("The Black Cat");
    }
}
