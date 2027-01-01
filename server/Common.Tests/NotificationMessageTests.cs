using VRCX.Common.Features.Notifications.Routing;

namespace VRCX.Common.Tests;

// The original's notificationMessage.test.js, case by case: the words a notification is shown and
// spoken with are decided where the notification is, on the server.
public class NotificationMessageTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);

    private static NotificationEvent Of(string kind) => new() { Kind = kind, CreatedAt = At };

    private static (string Title, string Body)? Message(NotificationEvent e, string message = "", string? name = null) => NotificationDecider.Message(e, message, name);

    public static IEnumerable<(string Kind, string? DisplayName, string? Message, string Title, string Body)> Fixed() =>
    [
        ("OnPlayerJoined", "Alice", null, "Alice", "has joined"),
        ("OnPlayerLeft", "Bob", null, "Bob", "has left"),
        ("OnPlayerJoining", "Alice", null, "Alice", "is joining"),
        ("Offline", "Alice", null, "Alice", "has logged out"),
        ("Friend", "Dave", null, "Dave", "is now your friend"),
        ("Unfriend", "Eve", null, "Eve", "is no longer your friend"),
        ("Blocked", "Troll", null, "Troll", "has blocked you"),
        ("Unblocked", "Troll", null, "Troll", "has unblocked you"),
        ("Muted", "Alice", null, "Alice", "has muted you"),
        ("Unmuted", "Alice", null, "Alice", "has unmuted you"),
        ("BlockedOnPlayerJoined", "Troll", null, "Troll", "Blocked user has joined"),
        ("BlockedOnPlayerLeft", "Troll", null, "Troll", "Blocked user has left"),
        ("MutedOnPlayerJoined", "MutedUser", null, "MutedUser", "Muted user has joined"),
        ("MutedOnPlayerLeft", "MutedUser", null, "MutedUser", "Muted user has left"),
        ("group.announcement", null, "Hello all", "Group Announcement", "Hello all"),
        ("group.event.created", null, "Party", "Group Event Created", "Party"),
        ("group.event.starting", null, "Party", "Group Event Starting", "Party"),
        ("group.informative", null, "Info msg", "Group Informative", "Info msg"),
        ("group.invite", null, "Join us", "Group Invite", "Join us"),
        ("group.joinRequest", null, "Request", "Group Join Request", "Request"),
        ("group.transfer", null, "Transfer ownership", "Group Transfer Request", "Transfer ownership"),
        ("group.queueReady", null, "Queue is ready", "Instance Queue Ready", "Queue is ready"),
        ("instance.closed", null, "Closed", "Instance Closed", "Closed"),
        ("External", null, "ext msg", "External", "ext msg"),
    ];

    [Test]
    [MethodDataSource(nameof(Fixed))]
    public async Task A_kind_reads_as_the_original_words_it(string kind, string? displayName, string? message, string title, string body)
    {
        await Assert.That(Message(Of(kind) with { DisplayName = displayName, Message = message })).IsEqualTo((title, body));
    }

    [Test]
    public async Task An_unknown_type_has_no_words()
    {
        await Assert.That(Message(Of("unknown"))).IsNull();
    }

    [Test]
    public async Task Presence_names_the_place()
    {
        var gps = Message(Of("GPS") with { DisplayName = "Alice", Location = "wrld_123", WorldName = "TestWorld" })!.Value;
        await Assert.That(gps).IsEqualTo(("Alice", "is in TestWorld"));
        var online = Message(Of("Online") with { DisplayName = "Alice", Location = "wrld_456", WorldName = "Lobby" })!.Value;
        await Assert.That(online).IsEqualTo(("Alice", "has logged in to Lobby"));
        await Assert.That(Message(Of("Online") with { DisplayName = "Alice", WorldName = "" })).IsEqualTo(("Alice", "has logged in"));
        await Assert.That(Message(Of("Status") with { DisplayName = "Alice", Status = "busy", StatusDescription = "working" })).IsEqualTo(("Alice", "status is now busy working"));
        // Upstream 8be7d6ce: notifications.bio.
        await Assert.That(Message(Of("Bio") with { DisplayName = "Alice" })).IsEqualTo(("Alice", "updated their bio"));
    }

    [Test]
    public async Task Notifications_name_their_sender()
    {
        var invite = Message(Of("invite") with { SenderUsername = "Bob", DetailsWorldId = "wrld_1", DetailsWorldName = "Hub" }, " (msg)")!.Value;
        await Assert.That(invite).IsEqualTo(("Bob", "has invited you to Hub  (msg)"));
        await Assert.That(Message(Of("requestInvite") with { SenderUsername = "Bob" }, ", please")).IsEqualTo(("Bob", "has requested an invite , please"));
        await Assert.That(Message(Of("inviteResponse") with { SenderUsername = "Bob" }, ", later")).IsEqualTo(("Bob", "has responded to your invite , later"));
        await Assert.That(Message(Of("requestInviteResponse") with { SenderUsername = "Bob" }, ", no")).IsEqualTo(("Bob", "has responded to your invite request , no"));
        await Assert.That(Message(Of("friendRequest") with { SenderUsername = "Charlie" })).IsEqualTo(("Charlie", "has sent you a friend request"));
        await Assert.That(Message(Of("boop") with { SenderUsername = "Eve", Message = "boop!" })).IsEqualTo(("Eve", "boop!"));
        await Assert.That(Message(Of("groupChange") with { SenderUsername = "Mod", Message = "rank up" })).IsEqualTo(("Mod", "rank up"));
        await Assert.That(Message(Of("DisplayName") with { PreviousDisplayName = "OldName", DisplayName = "NewName" })).IsEqualTo(("OldName", "changed their name to NewName"));
        await Assert.That(Message(Of("TrustLevel") with { DisplayName = "Alice", TrustLevel = "Known User" })).IsEqualTo(("Alice", "Trust level is now Known User"));
    }

    [Test]
    public async Task The_game_log_and_the_photon_stream_read_as_the_original()
    {
        var portal = Message(Of("PortalSpawn") with { DisplayName = "Alice", Location = "wrld_1:1", WorldName = "Room" })!.Value;
        await Assert.That(portal).IsEqualTo(("Alice", "has spawned a portal to Room public"));
        await Assert.That(Message(Of("PortalSpawn") with { DisplayName = "" })).IsEqualTo(("", "User has spawned a portal"));
        await Assert.That(Message(Of("VideoPlay") with { VideoName = "Cool Song" })).IsEqualTo(("Now playing", "Cool Song"));
        await Assert.That(Message(Of("VideoPlay") with { VideoName = "Cool Song", DisplayName = "Alice" })).IsEqualTo(("Now playing", "Cool Song (Alice)"));
        await Assert.That(Message(Of("Event") with { Data = "something happened" })).IsEqualTo(("Event", "something happened"));
        await Assert.That(Message(Of("AvatarChange") with { DisplayName = "Alice", Data = "CoolAvatar" })).IsEqualTo(("Alice", "changed into avatar CoolAvatar"));
        await Assert.That(Message(Of("ChatBoxMessage") with { DisplayName = "Alice", Text = "hello" })).IsEqualTo(("Alice", "said: hello"));
    }

    // The original's locationParser.test.js displayLocation cases.
    [Test]
    public async Task A_location_reads_as_the_originals_displayLocation()
    {
        foreach (var tag in new[] { "offline", "offline:offline" }) await Assert.That(NotificationDecider.DisplayLocation(tag, "Some World")).IsEqualTo("Offline");
        foreach (var tag in new[] { "private", "private:private" }) await Assert.That(NotificationDecider.DisplayLocation(tag, "Some World")).IsEqualTo("Private");
        foreach (var tag in new[] { "traveling", "traveling:traveling" }) await Assert.That(NotificationDecider.DisplayLocation(tag, "Some World")).IsEqualTo("Traveling");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345", "Test World")).IsEqualTo("Test World");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance", "Test World")).IsEqualTo("Test World public");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~private(usr_123)", "Test World")).IsEqualTo("Test World invite");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~private(usr_123)~canRequestInvite", "Test World")).IsEqualTo("Test World invite+");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~friends(usr_123)", "Test World")).IsEqualTo("Test World friends");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~hidden(usr_123)", "Test World")).IsEqualTo("Test World friends+");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~group(grp_123)", "Test World")).IsEqualTo("Test World group");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~group(grp_123)", "Test World", "My Group")).IsEqualTo("Test World group(My Group)");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~group(grp_123)~groupAccessType(public)", "Test World", "Test Group")).IsEqualTo("Test World groupPublic(Test Group)");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~group(grp_123)~groupAccessType(plus)", "Test World", "Test Group")).IsEqualTo("Test World groupPlus(Test Group)");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~private(usr_123)", "Test World", "Override Group")).IsEqualTo("Test World invite(Override Group)");
        // The original printed "undefined public" for a missing name; the port leaves it empty.
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance", "")).IsEqualTo(" public");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance", null)).IsEqualTo(" public");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_12345:instance~group(grp_123)", "Test World", "")).IsEqualTo("Test World group");
        // Local and malformed locations are the world name.
        await Assert.That(NotificationDecider.DisplayLocation("local:12345", "Local World")).IsEqualTo("Local World");
        await Assert.That(NotificationDecider.DisplayLocation("invalid-location", "Test World")).IsEqualTo("Test World");
        await Assert.That(NotificationDecider.DisplayLocation("", "Test World")).IsEqualTo("Test World");
        await Assert.That(NotificationDecider.DisplayLocation(null, "Test World")).IsEqualTo("Test World");
    }

    // The original's overlayDispatch.test.js notyGetImage cases; the user's pictures are the stored ones.
    [Test]
    public async Task A_picture_is_the_notifications_own_then_the_users()
    {
        await Assert.That(NotificationRouter.ImageUrl(Of("invite") with { ImageUrl = "https://img/own.png", UserId = "usr_1" }, "https://img/icon.png", null, null)).IsEqualTo("https://img/own.png");
        await Assert.That(NotificationRouter.ImageUrl(Of("Online") with { UserId = "usr_1" }, "https://img/icon.png", "https://img/pic.png", "https://img/thumb.png")).IsEqualTo("https://img/icon.png");
        await Assert.That(NotificationRouter.ImageUrl(Of("Online") with { UserId = "usr_1" }, "", "https://img/pic.png", "https://img/thumb.png")).IsEqualTo("https://img/pic.png");
        await Assert.That(NotificationRouter.ImageUrl(Of("Online") with { UserId = "usr_1" }, null, null, "https://img/thumb.png")).IsEqualTo("https://img/thumb.png");
        // A group gets no picture, nor does an event about nobody or a user with none stored.
        await Assert.That(NotificationRouter.ImageUrl(Of("group.announcement") with { UserId = "grp_1" }, "https://img/icon.png", null, null)).IsEqualTo("");
        await Assert.That(NotificationRouter.ImageUrl(Of("Event"), "https://img/icon.png", null, null)).IsEqualTo("");
        await Assert.That(NotificationRouter.ImageUrl(Of("Online") with { UserId = "usr_1" }, null, null, null)).IsEqualTo("");
    }

    [Test]
    public async Task A_name_override_replaces_who_it_is_about()
    {
        await Assert.That(Message(Of("OnPlayerJoined") with { DisplayName = "Alice" }, "", "NickAlice")).IsEqualTo(("NickAlice", "has joined"));
        await Assert.That(Message(Of("friendRequest") with { SenderUsername = "Bob" }, "", "NickBob")).IsEqualTo(("NickBob", "has sent you a friend request"));
        await Assert.That(Message(Of("DisplayName") with { PreviousDisplayName = "OldName", DisplayName = "NewName" }, "", "NickOld")).IsEqualTo(("NickOld", "changed their name to NewName"));
        await Assert.That(Message(Of("OnPlayerLeft") with { DisplayName = "Alice" }, "", "")).IsEqualTo(("Alice", "has left"));
        await Assert.That(Message(Of("OnPlayerLeft") with { DisplayName = "Alice" })).IsEqualTo(("Alice", "has left"));
    }

    // VrLocation.vue: the region's flag before the place a wrist row names, and a lock after a strict one.
    [Test]
    public async Task A_wrist_row_marks_the_place_it_names()
    {
        const string strict = "wrld_1:5~friends(usr_a)~region(jp)~strict";
        var gps = Of("GPS") with { DisplayName = "Alice", Location = strict, WorldName = "Room" };
        await Assert.That(NotificationDecider.WristPlace(gps)).IsEqualTo(("Room friends", "jp", true));
        await Assert.That(NotificationDecider.WristPlace(Of("Location") with { Location = strict, WorldName = "Room" })).IsEqualTo(("Room friends", "jp", true));
        await Assert.That(NotificationDecider.WristPlace(Of("invite") with { DetailsWorldId = strict, DetailsWorldName = "Room" })).IsEqualTo(("Room friends", "jp", true));
        // A tag that names no region is an instance in the US; one with no instance has no flag.
        await Assert.That(NotificationDecider.WristPlace(gps with { Location = "wrld_1:5" })).IsEqualTo(("Room public", "us", false));
        await Assert.That(NotificationDecider.WristPlace(gps with { Location = "wrld_1" })).IsEqualTo(("Room", "", false));
        await Assert.That(NotificationDecider.WristPlace(gps with { Location = "private" })).IsEqualTo(("Private", "", false));

        // A friend on the way here is only joining; on the way elsewhere the row says where to.
        var joining = Of("OnPlayerJoining") with { DisplayName = "Alice", Location = strict, WorldName = "Room" };
        await Assert.That(NotificationDecider.WristPlace(joining)).IsEqualTo(("", "", false));
        await Assert.That(NotificationDecider.WristPlace(joining with { TravelingElsewhere = true })).IsEqualTo(("Room friends", "jp", true));
        // A sentence that leaves the place out has nothing to mark.
        await Assert.That(NotificationDecider.WristPlace(Of("PortalSpawn") with { Location = strict })).IsEqualTo(("", "", false));
        await Assert.That(NotificationDecider.WristPlace(Of("Online") with { DisplayName = "Alice", Location = strict })).IsEqualTo(("", "", false));
        await Assert.That(NotificationDecider.WristPlace(Of("OnPlayerJoined") with { DisplayName = "Alice", Location = strict })).IsEqualTo(("", "", false));

        // The overlay finds the place in the sentence by the label.
        foreach (var e in new[] { gps, joining with { TravelingElsewhere = true }, Of("Online") with { DisplayName = "Alice", Location = strict, WorldName = "Room" } })
            await Assert.That(Message(e)!.Value.Body).EndsWith(NotificationDecider.WristPlace(e).Label);
    }

    [Test]
    public async Task The_one_line_text_is_the_originals_toNotificationText()
    {
        // Body only.
        await Assert.That(NotificationDecider.Text("Eve", "boop!", "boop")).IsEqualTo("boop!");
        await Assert.That(NotificationDecider.Text("Group Announcement", "Hello", "group.announcement")).IsEqualTo("Hello");
        await Assert.That(NotificationDecider.Text("Event", "data", "Event")).IsEqualTo("data");
        await Assert.That(NotificationDecider.Text("External", "msg", "External")).IsEqualTo("msg");
        await Assert.That(NotificationDecider.Text("Instance Closed", "closing", "instance.closed")).IsEqualTo("closing");
        // A colon after the title.
        await Assert.That(NotificationDecider.Text("Mod", "rank up", "groupChange")).IsEqualTo("Mod: rank up");
        await Assert.That(NotificationDecider.Text("Now playing", "Song", "VideoPlay")).IsEqualTo("Now playing: Song");
        await Assert.That(NotificationDecider.Text("", "rank up", "groupChange")).IsEqualTo("rank up");
        // The blocked and muted rows have a wording of their own.
        await Assert.That(NotificationDecider.Text("Troll", "x", "BlockedOnPlayerJoined")).IsEqualTo("Blocked user Troll has joined");
        await Assert.That(NotificationDecider.Text("Troll", "x", "BlockedOnPlayerLeft")).IsEqualTo("Blocked user Troll has left");
        await Assert.That(NotificationDecider.Text("Troll", "x", "MutedOnPlayerJoined")).IsEqualTo("Muted user Troll has joined");
        await Assert.That(NotificationDecider.Text("Troll", "x", "MutedOnPlayerLeft")).IsEqualTo("Muted user Troll has left");
        // Everything else: title, a space, body.
        await Assert.That(NotificationDecider.Text("Alice", "has joined", "OnPlayerJoined")).IsEqualTo("Alice has joined");
        await Assert.That(NotificationDecider.Text("Bob", "has logged out", "Offline")).IsEqualTo("Bob has logged out");
        await Assert.That(NotificationDecider.Text("", "User has spawned a portal", "PortalSpawn")).IsEqualTo("User has spawned a portal");
    }
}
