using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.API.Services;
using VRCX.Common.Live;
using VRCX.Common.Services;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// VRChat limits requests per IP, and the server shares one budget across every account. These pin
// the reads that used to go to VRChat every time: the hourly sync's GET groups/{id} for every group,
// GET /me on every sidebar reload, and the user dialog's live tabs on every open.
public sealed class VrchatRequestBudgetTests
{
    [Test]
    public async Task Clearing_one_copied_note_verifies_the_live_text_and_memo_before_one_write()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_copy", "Example");
        app.Vrchat.UserNote("usr_copy", "Original");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        async Task<bool> Clear(string expectedNote)
        {
            using var response = await app.Api.PostAsJsonAsync(app.AccountPath("user-notes/usr_copy/clear-copied"), new { expectedNote });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<bool>();
        }

        await Assert.That(await Clear("Old")).IsFalse();
        await Assert.That(app.Vrchat.Calls).IsEmpty();
        app.Vrchat.Json("users/usr_copy", """{"id":"usr_copy","note":"Original","displayName":"Example"}""");
        await Assert.That(await Clear("Original")).IsFalse();
        await app.Api.PutAsJsonAsync("/1/users/usr_copy/memo", new { memo = "Other\nOriginal" });
        app.Vrchat.Json("users/usr_copy", """{"id":"usr_copy","note":"Revised","displayName":"Example"}""");
        await Assert.That(await Clear("Original")).IsFalse();
        await Assert.That(app.Vrchat.Calls.Count(c => c == "POST userNotes")).IsEqualTo(0);
        app.Vrchat.ClearRequests();
        app.Vrchat.Json("users/usr_copy", """{"id":"usr_copy","note":"Original","displayName":"Example"}""");
        app.Vrchat.Json("userNotes", """{"id":"unt_copy","userId":"usr_me","targetUserId":"usr_copy","note":""}""");
        await Assert.That(await Clear("Original")).IsTrue();
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { "GET users/usr_copy", "POST userNotes" });
        await Assert.That((await app.GetJsonAsync(app.AccountPath("user-notes"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync("/1/users/usr_copy/memo")).GetProperty("memo").GetString()).IsEqualTo("Other\nOriginal");
    }

    [Test]
    public async Task Voice_commands_ask_VRChat_only_to_wear_an_avatar()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-voice-budget");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location("wrld_voice:1", "Voice"));
        app.Vrchat.ClearRequests();

        var session = (await app.GetJsonAsync("/1/voice/pc-voice-budget/context")).GetProperty("session").GetString();
        foreach (var action in new[] { "whoJoined", "dndOn", "dndOff", "wear" })
        {
            await Assert.That(app.Vrchat.Calls).IsEmpty();
            using var response = await app.Api.PostAsJsonAsync("/1/voice/pc-voice-budget/command",
                new { accountId = app.AccountId, session, commandId = Guid.NewGuid(), action, avatarId = action == "wear" ? "avtr_budget" : null });
            response.EnsureSuccessStatusCode();
        }

        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { "PUT avatars/avtr_budget/select" });
    }

    [Test]
    public async Task Concurrent_game_clients_share_one_player_refresh_per_tick()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_first", "First", u => u.Status("busy", "here"));
        app.Vrchat.User("usr_second", "Second", u => u.Status("busy", "here"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-shared-budget");
        await pc.GameRunningAsync(true);
        const string first = "output_log_2026-01-01_10-00-00.txt";
        const string second = "output_log_2026-01-01_10-01-00.txt";
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(at).InFile(first),
            GameLog.Location("wrld_first:1", "First").At(at.AddSeconds(1)).InFile(first),
            GameLog.PlayerJoined("First", "usr_first").At(at.AddSeconds(2)).InFile(first),
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(at.AddSeconds(3)).InFile(second),
            GameLog.Location("wrld_second:2", "Second").At(at.AddSeconds(4)).InFile(second),
            GameLog.PlayerJoined("Second", "usr_second").At(at.AddSeconds(5)).InFile(second));

        foreach (var id in new[] { "usr_first", "usr_second" })
        {
            app.Vrchat.ClearRequests();
            await app.Jobs.ProfileRefreshAsync();
            await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { $"GET users/{id}", $"GET profile/{id}" });
        }
        app.Vrchat.ClearRequests();
        await app.Jobs.ProfileRefreshAsync();
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    private sealed class ProfileTick(DateTimeOffset at) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = at;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task A_background_profile_read_is_due_once_after_a_day()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friend = app.Vrchat.Friend("usr_daily", "Daily");
        await app.LoginAsync();
        // The scenario clock can run milliseconds ahead of wall time during login.
        // Hold the tick still so the second query is exactly at the daily boundary.
        var now = app.Time.GetUtcNow();
        var tick = new ProfileTick(now.AddMinutes(-1));
        var loop = ActivatorUtilities.CreateInstance<ProfileRefreshService>(app.Services, tick);
        await using var db = app.CreateDbContext();
        var fetched = now.AddDays(-1);
        await db.Users.Where(u => u.Id == friend.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.ProfileFetchedAt, fetched));
        app.Vrchat.ClearRequests();

        await Assert.That(await loop.RefreshOneAsync(app.AccountId!, CancellationToken.None)).IsNull();
        tick.Now = now;
        await Assert.That(await loop.RefreshOneAsync(app.AccountId!, CancellationToken.None)).IsEqualTo(friend.Id);
        await Assert.That(await loop.RefreshOneAsync(app.AccountId!, CancellationToken.None)).IsNull();
        await Assert.That(app.Vrchat.CountOf("GET", $"profile/{friend.Id}")).IsEqualTo(1);
    }

    [Test]
    public async Task Only_hourly_player_moderations_require_activity_in_the_last_hour()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string path = "auth/user/playermoderations";
        await app.LoginAsync(sync: false);
        app.Vrchat.AssertCalled("GET", path);

        foreach (int? minutes in new int?[] { 59, null, 60, 61 })
        {
            app.Vrchat.Me!.Json["last_activity"] = minutes is int age ? app.Time.GetUtcNow().AddMinutes(-age) : null;
            app.Vrchat.ClearRequests();
            await app.Jobs.FullSyncAsync();
            await Assert.That(app.Vrchat.Calls.Count(c => c == "GET auth/user")).IsEqualTo(1);
            await Assert.That(app.Vrchat.Calls.Count(c => c == "GET " + path)).IsEqualTo(minutes == 59 ? 1 : 0);
        }

        app.Vrchat.ClearRequests();
        (await app.Api.PostAsync(app.AccountPath("moderations/refresh"), null)).EnsureSuccessStatusCode();
        app.Vrchat.AssertCalled("GET", path);
    }

    [Test]
    public async Task A_failed_friend_page_does_not_skip_hourly_moderations_after_a_recent_profile()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync(sync: false);
        app.Vrchat.Me!.Json["last_activity"] = app.Time.GetUtcNow().AddMinutes(-5);
        app.Vrchat.Status("auth/user/friends", HttpStatusCode.ServiceUnavailable);
        app.Vrchat.ClearRequests();

        await app.Jobs.FullSyncAsync();

        await Assert.That(app.Vrchat.Calls.Count(c => c == "GET auth/user")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/playermoderations")).IsEqualTo(1);
    }

    [Test]
    public async Task Players_sort_pages_remote_worlds_once_and_local_refresh_returns_counts_without_another_lookup()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        for (var i = 0; i < 51; i++)
        {
            app.Vrchat.World($"wrld_busy{i}", "Busy", w => w.Set("occupants", 42));
            app.Vrchat.Favorite("world", $"wrld_busy{i}", "worlds1");
        }
        app.Vrchat.World("wrld_refresh", "Refresh", w => w.Set("occupants", 0));
        app.Vrchat.ClearRequests();

        var remote = await app.GetJsonAsync(app.AccountPath("favorites/world-occupants"));
        await Assert.That(remote.GetProperty("wrld_busy50").GetInt32()).IsEqualTo(42);
        using var refreshed = await app.Api.PostAsync(app.AccountPath("favorites/local/refresh?type=world&targetId=wrld_refresh"), null);
        refreshed.EnsureSuccessStatusCode();
        var result = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(result.GetProperty("occupants").GetInt32()).IsEqualTo(0);
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[]
        {
            "GET worlds/favorites?n=50&offset=0", "GET worlds/favorites?n=50&offset=50",
            "GET worlds/wrld_refresh"
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Refreshed_labels_ask_VRChat_once_for_each_unknown_id_and_never_for_a_known_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_label_known", "Known");
        app.Vrchat.World("wrld_label_new", "New World");
        app.Vrchat.Group("grp_label_new", "New Group");
        app.Vrchat.Fail("GET", "groups/grp_label_private", HttpStatusCode.Forbidden);
        await app.LoginAsync();
        var known = $"/1/locations/labels?ids=wrld_label_known&refresh=true&account={app.AccountId}";
        await app.GetJsonAsync(known);
        app.Vrchat.ClearRequests();

        // One VRChat refuses and one it does not have leave the others their names.
        var url = $"/1/locations/labels?ids=wrld_label_known,wrld_label_new,wrld_label_new,grp_label_new,grp_label_private,wrld_label_gone&refresh=true&account={app.AccountId}";
        for (var i = 0; i < 2; i++)
        {
            var labels = await app.GetJsonAsync(url);
            await Assert.That(labels.EnumerateArray().Select(l => l.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "Known", "New World", "New Group" });
        }
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[]
        {
            "GET worlds/wrld_label_new", "GET groups/grp_label_new?includeRoles=true",
            "GET groups/grp_label_private?includeRoles=true", "GET worlds/wrld_label_gone"
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Refreshed_labels_are_kept_when_another_request_stores_one_of_them_first(bool local)
    {
        var race = new StoresAWorldFirst("wrld_label_raced");
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions
        {
            Local = local,
            ConfigureServices = s => s.ConfigureDbContext<VRCX.Common.VrcxDb.VrcxContext>((_, options) => options.AddInterceptors(race)),
        });
        app.Vrchat.World("wrld_label_raced", "Raced World");
        app.Vrchat.World("wrld_label_other", "Other World");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        race.Other = app.CreateDbContext;

        var labels = await app.GetJsonAsync($"/1/locations/labels?ids=wrld_label_raced,wrld_label_other&refresh=true&account={app.AccountId}");

        await Assert.That(race.Raced).IsTrue();
        await Assert.That(labels.EnumerateArray().Select(l => l.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "Raced World", "Other World" });
        // Only the store is tried again, not VRChat.
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { "GET worlds/wrld_label_raced", "GET worlds/wrld_label_other" });
    }

    /// <summary>Stores a world through another context just before the first save that would add it.</summary>
    private sealed class StoresAWorldFirst(string id) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public Func<VRCX.Common.VrcxDb.VrcxContext>? Other { get; set; }
        public bool Raced { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Raced || Other is null || !eventData.Context!.ChangeTracker.Entries<VRCX.Common.VrcxDb.World>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Id == id)) return result;
            Raced = true;
            await using var db = Other();
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = id, Name = "Stored first" });
            await db.SaveChangesAsync(cancellationToken);
            return result;
        }
    }

    [Test]
    public async Task Refreshed_labels_need_a_session_only_when_something_is_unknown()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = "wrld_label_stored", Name = "Stored" });
            await db.SaveChangesAsync();
        }
        var stored = await app.GetJsonAsync("/1/locations/labels?ids=wrld_label_stored&refresh=true");
        await Assert.That(stored.GetArrayLength()).IsEqualTo(1);
        using var refused = await app.Api.GetAsync("/1/locations/labels?ids=wrld_label_stored,wrld_label_unknown&refresh=true");
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task The_favorites_page_reads_only_limits_and_the_full_picker_keeps_an_ungrouped_favorite()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Favorite("world", "wrld_ungrouped", "worlds1");
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        await db.Favorites.Where(f => f.TargetId == "wrld_ungrouped").ExecuteUpdateAsync(s => s.SetProperty(f => f.GroupName, (string?)null));
        app.Vrchat.ClearRequests();

        var slots = await app.GetJsonAsync(app.AccountPath("favorites/slots?type=world"));
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { "GET auth/user/favoritelimits" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        app.Vrchat.ClearRequests();

        var picker = await app.GetJsonAsync(app.AccountPath("favorites/picker?type=world&targetId=wrld_ungrouped"));
        await Assert.That(picker.GetProperty("groups").GetRawText()).IsEqualTo(slots.GetRawText());
        await Assert.That(picker.GetProperty("current").GetProperty("displayName").GetString()).IsEqualTo("Favorites");
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { "GET auth/user/favoritelimits", "GET auth/user" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_known_friend_gaining_an_icon_only_fetches_the_new_image_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_budget_avatar", "Alice")
            .Set("iconUrl", "").Set("bannerType", "avatarBanner")
            .Set("bannerUrl", "https://api.vrchat.cloud/api/1/file/file_banner/1/file");
        app.Vrchat.Json("file/file_cat", """{"id":"file_cat","name":"Avatar - Cat - Image - v1","ownerId":"usr_owner","tags":[],"versions":[{"version":0}]}""");
        await app.LoginAsync();

        alice.Set("iconUrl", "https://api.vrchat.cloud/api/1/file/file_cat/1/file");
        await app.Pipeline.FriendUpdateAsync(alice);
        await app.Pipeline.FriendUpdateAsync(alice);

        app.Vrchat.AssertNotCalled("GET", "file/file_banner");
        await Assert.That(app.Vrchat.CountOf("GET", "file/file_cat")).IsEqualTo(1);
        await using var db = app.CreateDbContext();
        var change = await db.UserAvatarChanges.SingleAsync(x => x.UserId == alice.Id);
        await Assert.That(change.AvatarName).IsEqualTo("Cat");
        await Assert.That(change.PreviousImageUrl).IsNull();
    }

    [Test]
    public async Task Login_and_reconnect_page_both_notification_feeds_and_ignored_requests_but_the_hourly_sync_only_checks_recent_rows()
    {
        await using var app = await VrcxScenario.StartAsync();
        var sender = app.Vrchat.User("usr_budget_invites", "Sender");
        for (var i = 0; i < 101; i++)
        {
            app.Vrchat.Notification("invite", sender);
            app.Vrchat.NotificationV2("group.announcement");
            app.Vrchat.IgnoredFriendRequest(app.Vrchat.User($"usr_budget_ignored_{i}", $"Requester {i}"));
        }
        string[] Calls() => app.Vrchat.Calls.Where(c => c.StartsWith("GET auth/user/notifications?", StringComparison.Ordinal)
            || c.StartsWith("GET notifications?", StringComparison.Ordinal)).ToArray();
        string[] pages =
        [
            "GET auth/user/notifications?n=100&offset=0", "GET auth/user/notifications?n=100&offset=100",
            "GET notifications?n=100&offset=0", "GET notifications?n=100&offset=100",
            "GET auth/user/notifications?n=100&offset=0&hidden=true", "GET auth/user/notifications?n=100&offset=100&hidden=true",
        ];
        // The login already starts a full sync. Skip the scenario's extra manual sync.
        await app.LoginAsync(sync: false);
        await Assert.That(Calls()).IsEquivalentTo(pages, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Notifications.CountAsync()).IsEqualTo(303);
        await Assert.That(await db.Notifications.CountAsync(n => n.Type == "ignoredFriendRequest" && !n.Hidden)).IsEqualTo(101);

        app.Vrchat.ClearRequests();
        app.Vrchat.Notification("invite", sender, id: "not_missed");
        await app.Pipeline.ReconnectedAsync();
        await Assert.That(Calls()).IsEquivalentTo(pages, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await db.Notifications.AnyAsync(n => n.Id == "not_missed")).IsTrue();

        app.Vrchat.ClearRequests();
        await app.Jobs.FullSyncAsync();
        await Assert.That(Calls()).IsEquivalentTo(new[] { pages[0], pages[2] }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await db.Notifications.CountAsync(n => n.Type == "ignoredFriendRequest" && !n.Hidden)).IsEqualTo(101);
    }

    private static async Task<JsonElement[]> GroupChangesAsync(VrcxScenario app) =>
        (await app.GetJsonAsync(app.AccountPath("notifications?pageSize=500"))).GetProperty("items").EnumerateArray()
            .Where(n => n.GetProperty("type").GetString() == "groupChange").ToArray();

    private static async Task BackdateGroupsAsync(VrcxScenario app, TimeSpan by)
    {
        await using var db = app.CreateDbContext();
        await db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.FetchedAt, g => g.FetchedAt - by));
    }

    // ---- the hourly full sync's groups -------------------------------------

    [Test]
    public async Task The_full_sync_reads_a_group_again_only_when_its_list_entry_changed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_budget_club", "Club");
        var guild = app.Vrchat.Group("grp_budget_guild", "Guild");
        app.Vrchat.Member(me.Id, club);
        app.Vrchat.Member(me.Id, guild);
        await app.LoginAsync();
        app.Vrchat.AssertCalled("GET", "groups/grp_budget_club");

        app.Vrchat.ClearRequests();
        await app.Jobs.FullSyncAsync();
        app.Vrchat.AssertCalled("GET", $"users/{me.Id}/groups");
        app.Vrchat.AssertNotCalled("GET", "groups/grp_budget_club");
        app.Vrchat.AssertNotCalled("GET", "groups/grp_budget_guild");

        club.Set("memberCount", 2);
        app.Vrchat.ClearRequests();
        await app.Jobs.FullSyncAsync();
        app.Vrchat.AssertCalled("GET", "groups/grp_budget_club");
        app.Vrchat.AssertNotCalled("GET", "groups/grp_budget_guild");
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Groups.SingleAsync(g => g.Id == "grp_budget_club")).MemberCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_group_not_read_for_a_day_is_read_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        app.Vrchat.Member(me.Id, app.Vrchat.Group("grp_budget_old", "Old"));
        await app.LoginAsync();

        await BackdateGroupsAsync(app, AccountSyncService.GroupMaxAge + TimeSpan.FromMinutes(1));
        app.Vrchat.ClearRequests();
        await app.Jobs.FullSyncAsync();

        app.Vrchat.AssertCalled("GET", "groups/grp_budget_old");
    }

    [Test]
    public async Task A_new_owner_in_the_group_list_still_logs_a_group_change()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_budget_owner", "Club");
        app.Vrchat.Member(me.Id, club);
        await app.LoginAsync();
        await Assert.That(await GroupChangesAsync(app)).IsEmpty();

        club.Set("ownerId", "usr_budget_new_owner");
        await app.Jobs.FullSyncAsync();

        app.Vrchat.AssertCalled("GET", "groups/grp_budget_owner");
        var messages = (await GroupChangesAsync(app)).Select(n => n.GetProperty("message").GetString()).ToList();
        await Assert.That(messages.Count(m => m!.StartsWith("Owner changed from usr_group_owner to", StringComparison.Ordinal))).IsEqualTo(1);
    }

    // The list does not carry the account's roles: a role change the pipeline missed shows once the
    // group's full record is read again, within a day.
    [Test]
    public async Task A_role_change_logs_a_group_change_when_the_full_record_is_read_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_budget_roles", "Club");
        club.Set("roles", new JsonArray(new JsonObject { ["id"] = "grol_budget_officer", ["groupId"] = club.Json["id"]!.GetValue<string>(), ["name"] = "Officer" }));
        club.Set("myMember", new JsonObject { ["userId"] = me.Id, ["roleIds"] = new JsonArray() });
        app.Vrchat.Member(me.Id, club);
        await app.LoginAsync();

        club.Set("myMember", new JsonObject { ["userId"] = me.Id, ["roleIds"] = new JsonArray("grol_budget_officer") });
        await app.Jobs.FullSyncAsync();
        await Assert.That(await GroupChangesAsync(app)).IsEmpty();

        await BackdateGroupsAsync(app, AccountSyncService.GroupMaxAge + TimeSpan.FromMinutes(1));
        await app.Jobs.FullSyncAsync();

        var messages = (await GroupChangesAsync(app)).Select(n => n.GetProperty("message").GetString()!).ToList();
        await Assert.That(messages).IsEquivalentTo(["Role Officer added"]);
    }

    // ---- GET /me -------------------------------------------------------------

    [Test]
    public async Task The_own_row_is_answered_from_the_last_auth_user_for_a_minute()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("join me", "around"));
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var first = await app.GetJsonAsync(app.AccountPath("me"));
        var second = await app.GetJsonAsync(app.AccountPath("me"));

        app.Vrchat.AssertNotCalled("GET", "auth/user");
        await Assert.That(first.GetProperty("status").GetString()).IsEqualTo("join me");
        await Assert.That(second.GetProperty("statusDescription").GetString()).IsEqualTo("around");

        // Older than a minute, or asked for, it is read again.
        app.Time.Advance(CurrentUserCache.MaxAge + TimeSpan.FromSeconds(1));
        await app.GetJsonAsync(app.AccountPath("me"));
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(1);
        await app.GetJsonAsync(app.AccountPath("me?refresh=true"));
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(2);
    }

    [Test]
    public async Task A_pipeline_user_update_shows_in_the_own_row_without_asking_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe(configure: u => u.Status("active", "before"));
        await app.LoginAsync();
        await app.GetJsonAsync(app.AccountPath("me"));
        app.Vrchat.ClearRequests();

        me.Status("busy", "after");
        await app.Pipeline.UserUpdateAsync();
        var row = await app.GetJsonAsync(app.AccountPath("me"));

        app.Vrchat.AssertNotCalled("GET", "auth/user");
        await Assert.That(row.GetProperty("status").GetString()).IsEqualTo("busy");
        await Assert.That(row.GetProperty("statusDescription").GetString()).IsEqualTo("after");
    }

    [Test]
    public async Task The_sidebar_refresh_reads_auth_user_once_and_the_own_row_follows_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe(configure: u => u.Status("active", "before"));
        await app.LoginAsync();
        await app.GetJsonAsync(app.AccountPath("me"));
        me.Status("ask me", "changed elsewhere");
        app.Vrchat.ClearRequests();

        // The refresh button: POST friends/refresh, then GET /me.
        var refresh = await app.Api.PostAsync(app.AccountPath("friends/refresh"), null);
        await Assert.That(refresh.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var row = await app.GetJsonAsync(app.AccountPath("me"));

        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(1);
        await Assert.That(row.GetProperty("status").GetString()).IsEqualTo("ask me");
    }

    [Test]
    public async Task A_change_vrchat_does_not_answer_with_the_account_reads_it_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        app.Vrchat.World("wrld_budget_home", "Home");
        await app.LoginAsync();
        await app.GetJsonAsync(app.AccountPath("me"));
        app.Vrchat.ClearRequests();

        var home = await app.Api.PutAsync(app.AccountPath("home/wrld_budget_home"), null);
        await Assert.That(home.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await app.GetJsonAsync(app.AccountPath("me"));

        app.Vrchat.AssertCalled("GET", "auth/user");
    }

    // ---- the user dialog's live tabs -------------------------------------------

    [Test]
    public async Task A_users_dialog_tabs_are_read_from_vrchat_once_in_five_minutes()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_budget_alice", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        foreach (var tab in new[] { "mutual-counts", "public-profile", "groups" })
            for (var i = 0; i < 3; i++)
                await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/{tab}"));

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/mutuals")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"profile/{alice.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/groups")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/groups/represented")).IsEqualTo(1);

        app.Time.Advance(VrchatReadCache.DialogTtl + TimeSpan.FromSeconds(1));
        await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/mutual-counts"));
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/mutuals")).IsEqualTo(2);
    }

    // The user dialog's refresh fetches the user and forgets the tabs it keeps, by the same names
    // the tabs are kept under, so they are read again.
    [Test]
    public async Task Refreshing_a_user_reads_the_dialogs_tabs_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_budget_tabs", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        string[] tabs = ["mutual-counts", "public-profile", "groups"];
        foreach (var tab in tabs) await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/{tab}"));

        await app.GetJsonAsync($"/1/users/{alice.Id}?refresh=true&account={app.AccountId}");
        foreach (var tab in tabs) await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/{tab}"));

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/mutuals")).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/groups")).IsEqualTo(2);
        // The refresh reads the profile itself and keeps it for the profile tab: one request for the
        // first open and one for the refresh.
        await Assert.That(app.Vrchat.CountOf("GET", $"profile/{alice.Id}")).IsEqualTo(2);
    }

    // The original's dialog refresh is showUserDialog again: users/{id} and one profile/{id}
    // (updateUserDialogProfile). Here the refresh fetches the profile to store it, and the profile tab
    // that follows reads that one instead of asking VRChat a second time.
    [Test]
    public async Task Refreshing_a_users_dialog_asks_vrchat_for_their_profile_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_budget_profile", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        await app.GetJsonAsync($"/1/users/{alice.Id}?refresh=true&account={app.AccountId}");
        await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/public-profile"));

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"profile/{alice.Id}")).IsEqualTo(1);
    }

    [Test]
    public async Task A_write_through_the_api_drops_what_was_kept()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_budget_write", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/mutual-counts"));
        var memo = await app.Api.PutAsJsonAsync($"/1/users/{alice.Id}/memo", new { memo = "hi" });
        await Assert.That(memo.IsSuccessStatusCode).IsTrue();
        await app.GetJsonAsync(app.AccountPath($"users/{alice.Id}/mutual-counts"));

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}/mutuals")).IsEqualTo(2);
    }

    [Test]
    public async Task Group_instances_and_an_instances_live_state_are_kept_briefly()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string location = "wrld_budget_live:1~region(eu)";
        app.Vrchat.World("wrld_budget_live", "Live");
        app.Vrchat.Instance(location);
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        for (var i = 0; i < 3; i++)
        {
            await app.GetJsonAsync(app.AccountPath("group-instances"));
            await app.GetJsonAsync(app.AccountPath($"instances/live?location={Uri.EscapeDataString(location)}"));
        }

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{app.AccountId}/instances/groups")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Requests.Count(r => r.Path.StartsWith("instances/", StringComparison.Ordinal))).IsEqualTo(1);

        app.Time.Advance(VrchatReadCache.LiveInstanceTtl + TimeSpan.FromSeconds(1));
        await app.GetJsonAsync(app.AccountPath($"instances/live?location={Uri.EscapeDataString(location)}"));
        await app.GetJsonAsync(app.AccountPath("group-instances"));
        await Assert.That(app.Vrchat.Requests.Count(r => r.Path.StartsWith("instances/", StringComparison.Ordinal))).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{app.AccountId}/instances/groups")).IsEqualTo(1);
    }

    [Test]
    public async Task A_refresh_asked_for_again_within_30_seconds_does_not_reach_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string location = "wrld_budget_refresh:7~region(eu)";
        var bob = app.Vrchat.User("usr_budget_bob", "Bob");
        app.Vrchat.World("wrld_budget_refresh", "Refresh");
        app.Vrchat.Group("grp_budget_refresh", "Refresh");
        app.Vrchat.Instance(location);
        await app.LoginAsync();
        var account = app.AccountId;
        string[] paths =
        [
            $"/1/users/{bob.Id}?refresh=true&account={account}",
            $"/1/worlds/wrld_budget_refresh?refresh=true&account={account}",
            $"/1/groups/grp_budget_refresh?refresh=true&account={account}",
            $"/1/instances/{Uri.EscapeDataString(location)}?refresh=true&account={account}",
        ];
        app.Vrchat.ClearRequests();

        foreach (var path in paths)
        {
            await app.GetJsonAsync(path);
            await app.GetJsonAsync(path);
        }

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "worlds/wrld_budget_refresh")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "groups/grp_budget_refresh")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Requests.Count(r => r.Path.StartsWith("instances/", StringComparison.Ordinal))).IsEqualTo(1);

        app.Time.Advance(VrchatReadCache.RefreshMinAge + TimeSpan.FromSeconds(1));
        await app.GetJsonAsync(paths[0]);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}")).IsEqualTo(2);
    }

    // ---- friend presence -----------------------------------------------------

    // The 5-minute refresh reads VRChat's own online/active id lists from the getCurrentUser it makes
    // anyway. A friend is asked about only when those lists and the stored state disagree; the
    // pipeline's own contradictions and a reconnect are pinned in FriendPresenceTests.
    [Test]
    public async Task The_five_minute_refresh_asks_about_no_friend_while_the_lists_agree_with_what_is_stored()
    {
        await using var app = await VrcxScenario.StartAsync();
        var online = app.Vrchat.Friend("usr_budget_online", "Online", u => u.OnlineAt("wrld_budget:1~region(eu)"));
        var offline = app.Vrchat.Friend("usr_budget_offline", "Offline");
        await app.LoginAsync();
        var before = app.Vrchat.Calls.Count;

        await app.Jobs.FriendSyncAsync();
        await app.Jobs.FriendSyncAsync();

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{online.Id}")).IsEqualTo(0);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{offline.Id}")).IsEqualTo(0);
        // One getCurrentUser per refresh and nothing else.
        await Assert.That(app.Vrchat.Calls.Count - before).IsEqualTo(2);
    }

    [Test, Regressions.Pr(899)]
    public async Task Pr_899_many_missed_friends_cost_one_current_user_read_and_one_page_per_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = Enumerable.Range(0, AccountSyncService.ReconcileRefetchLimit + 1)
            .Select(i => app.Vrchat.Friend($"usr_budget_many{i}", $"Friend {i}")).ToList();
        await app.LoginAsync();
        foreach (var friend in friends) friend.OnlineAt("wrld_budget:1~region(eu)");
        app.Vrchat.ClearRequests();

        await app.Jobs.FriendSyncAsync();

        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsEqualTo(2);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(3);
    }

    // VRChat's lists and its own record of a friend can disagree for as long as they like.
    [Test]
    public async Task A_friend_the_lists_call_online_and_their_record_does_not_is_asked_about_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.Friend("usr_budget_bob", "Bob");
        await app.LoginAsync();
        var record = bob.Json.DeepClone().ToJsonString();
        app.Vrchat.Json("GET", $"users/{bob.Id}", record);
        bob.OnlineAt("wrld_budget:1~region(eu)");

        for (var i = 0; i < 3; i++)
        {
            app.Time.Advance(AccountSyncService.RefetchThrottle + TimeSpan.FromSeconds(1));
            await app.Jobs.FriendSyncAsync();
        }

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}")).IsEqualTo(1);
    }

    [Test]
    public async Task A_resumed_session_or_reconnect_catches_up_only_on_a_working_socket()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_budget_gap", "Alice");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        await app.Pipeline.OpenAfterGapAsync(false);
        await app.Pipeline.OpenAfterGapAsync(false);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(0);
        await app.Pipeline.OpenAfterGapAsync(true);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "notifications")).IsEqualTo(1);
    }

    // A socket that keeps dropping reconnects faster than the friend list can be read.
    [Test]
    public async Task Reconnects_while_the_friend_list_is_being_read_cost_one_more_read_not_one_each()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_budget_alice", "Alice");
        await app.LoginAsync();
        var before = app.Vrchat.CountOf("GET", "auth/user");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => app.Pipeline.ReconnectedAsync()));

        // One getCurrentUser per friend list read: the one under way and at most one more after it.
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user") - before).IsLessThanOrEqualTo(2);
    }

    // ---- status automation by rules ----------------------------------------
    // The rules write the status with PUT users/{id}, after one GET auth/user to see what VRChat
    // has. Both are counted: a rule may match for hours, and its conditions may change every second.

    private static int StatusWrites(VrcxScenario app) => app.Vrchat.CountOf("PUT", $"users/{app.AccountId}");

    [Test]
    public async Task A_status_rule_that_keeps_matching_writes_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-budget-rules");
        await pc.GameRunningAsync(true);
        await StatusAutomationTests.SaveAsync(app, context: [StatusAutomationTests.Rule("in game", "busy", "in game", when: new() { InInstance = true })]);
        await app.Jobs.StatusRulesAsync();
        app.Vrchat.ClearRequests();

        await pc.SendLogAsync(GameLog.Location("wrld_budget_rules:1~region(eu)", "Rules"), GameLog.PlayerJoined("Me", app.AccountId));
        await app.Jobs.StatusRulesAsync();
        await Assert.That(StatusWrites(app)).IsEqualTo(1);

        // Twenty players come and go, the loop runs after each, and the clock ticks for an hour.
        for (var i = 0; i < 20; i++)
        {
            await pc.SendLogAsync(GameLog.PlayerJoined($"Guest {i}", $"usr_budget_guest{i:D2}"));
            await app.Jobs.StatusRulesAsync();
            if (i % 2 == 0) await pc.SendLogAsync(GameLog.PlayerLeft($"Guest {i}", $"usr_budget_guest{i:D2}"));
            app.Time.Advance(TimeSpan.FromMinutes(3));
            await app.Jobs.StatusRulesAsync();
            await app.Jobs.StatusRulesTickAsync();
        }

        await Assert.That(StatusWrites(app)).IsEqualTo(1);
        // VRChat is asked what the status is only when a write is due.
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Requests.Count).IsEqualTo(2);
    }

    private static async Task<DateTimeOffset?> LastStatusWriteAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        return (await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == app.AccountId)).StatusAutomationState.LastWriteAt;
    }

    /// <summary>
    /// One pass of the status rules' loop, held to the spacing by the clock the runner reads and not
    /// by how long the pass took: a write comes no sooner than the spacing after the write before
    /// it, and a write is put off only while that spacing has not passed. The scenario clock runs
    /// with the wall clock, so a count of writes over a number of passes would depend on how fast
    /// the machine made them. Returns how many writes the pass made.
    /// </summary>
    private static async Task<int> SpacedStatusPassAsync(VrcxScenario app)
    {
        var spacing = VRCX.Common.Features.StatusAutomation.StatusAutomationRunner.MinWriteSpacing;
        var last = await LastStatusWriteAsync(app);
        var writesBefore = StatusWrites(app);
        // The runner reads the clock after this, so its own reading is later.
        var before = app.Time.GetUtcNow();
        var results = await app.Jobs.StatusRulesAsync();

        var written = results.Count(r => r.Outcome == VRCX.Common.Features.StatusAutomation.StatusRunOutcome.Written);
        await Assert.That(written).IsLessThanOrEqualTo(1);
        await Assert.That(StatusWrites(app) - writesBefore).IsEqualTo(written);
        var now = await LastStatusWriteAsync(app);
        if (written == 1)
        {
            await Assert.That(now).IsNotNull();
            if (last is { } previous) await Assert.That(now!.Value - previous).IsGreaterThanOrEqualTo(spacing);
        }
        else await Assert.That(now).IsEqualTo(last);
        if (results.Any(r => r.Outcome == VRCX.Common.Features.StatusAutomation.StatusRunOutcome.Deferred))
        {
            await Assert.That(last).IsNotNull();
            await Assert.That(before - last!.Value).IsLessThan(spacing);
        }
        return written;
    }

    [Test]
    public async Task Status_rule_conditions_that_flap_write_no_more_often_than_the_originals_auto_status()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-budget-flap");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location("wrld_budget_flap:1~region(eu)", "Flap"), GameLog.PlayerJoined("Me", app.AccountId));
        await StatusAutomationTests.SaveAsync(app, context: [StatusAutomationTests.Rule("company", "ask me", when: new() { MinPlayers = 2 })]);
        await app.Jobs.StatusRulesAsync();
        app.Vrchat.ClearRequests();
        await Assert.That(await LastStatusWriteAsync(app)).IsNull();
        var spacing = VRCX.Common.Features.StatusAutomation.StatusAutomationRunner.MinWriteSpacing;

        // Someone joins and leaves ten times: the first join is written at once, and nothing else
        // until the spacing has passed since the write before. Each pass is held to that by the
        // clock (SpacedStatusPassAsync), so a slow machine that takes longer than the spacing over
        // these passes is held to the same rule as a fast one that makes them all inside it.
        var started = app.Time.GetUtcNow();
        var written = 0;
        for (var i = 0; i < 10; i++)
        {
            await pc.SendLogAsync(GameLog.PlayerJoined("Flapper", "usr_budget_flapper"));
            written += await SpacedStatusPassAsync(app);
            if (i == 0) await Assert.That(written).IsEqualTo(1);
            await pc.SendLogAsync(GameLog.PlayerLeft("Flapper", "usr_budget_flapper"));
            written += await SpacedStatusPassAsync(app);
        }
        await Assert.That(StatusWrites(app)).IsEqualTo(written);
        await Assert.That(written).IsLessThanOrEqualTo((int)((app.Time.GetUtcNow() - started) / spacing) + 1);
        // VRChat is asked what the status is only when a write is due.
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(written);

        // Once the spacing has passed, the write that is due is made and none is put off: back to
        // what it was, since they left.
        app.Time.Advance(spacing + TimeSpan.FromSeconds(1));
        var due = await app.Jobs.StatusRulesAsync();
        await Assert.That(due.Any(r => r.Outcome == VRCX.Common.Features.StatusAutomation.StatusRunOutcome.Deferred)).IsFalse();
        written += due.Count(r => r.Outcome == VRCX.Common.Features.StatusAutomation.StatusRunOutcome.Written);
        await Assert.That(StatusWrites(app)).IsEqualTo(written);
        // The status changed twice, to "ask me" and back, however the passes fell: an even count.
        await Assert.That(written % 2).IsEqualTo(0);
        await Assert.That((string?)app.Vrchat.Me!.Json["status"]).IsEqualTo("active");

        // Flapping on for a minute of real play, one pass of the loop a second: never more than
        // one write per spacing, and the writes do go on.
        var before = StatusWrites(app);
        started = app.Time.GetUtcNow();
        for (var second = 0; second < 30; second++)
        {
            app.Time.Advance(TimeSpan.FromSeconds(1));
            await pc.SendLogAsync(second % 2 == 0 ? GameLog.PlayerJoined("Flapper", "usr_budget_flapper") : GameLog.PlayerLeft("Flapper", "usr_budget_flapper"));
            await SpacedStatusPassAsync(app);
        }
        await Assert.That(StatusWrites(app) - before).IsGreaterThanOrEqualTo(1);
        await Assert.That(StatusWrites(app) - before).IsLessThanOrEqualTo((int)((app.Time.GetUtcNow() - started) / spacing) + 1);
    }

    [Test]
    public async Task A_time_rule_writes_at_its_start_and_at_its_end_only()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        await app.LoginAsync();
        await StatusAutomationTests.SaveAsync(app, time: [StatusAutomationTests.Rule("hour", "busy", "for an hour", when: StatusAutomationTests.WindowInTenMinutes(app))]);
        await app.Jobs.StatusRulesAsync();
        app.Vrchat.ClearRequests();

        // Two hours of the minute's tick, across the window's start and its end.
        var written = 0;
        for (var minute = 0; minute < 120; minute++)
        {
            app.Time.Advance(TimeSpan.FromMinutes(1));
            written += await app.Jobs.StatusRulesTickAsync();
            await app.Jobs.StatusRulesAsync();
        }

        await Assert.That(written).IsEqualTo(2);
        await Assert.That(StatusWrites(app)).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(2);
        await Assert.That((string?)app.Vrchat.Me!.Json["status"]).IsEqualTo("active");
        await Assert.That((string?)app.Vrchat.Me.Json["statusDescription"]).IsEqualTo("hello");
    }

    // ---- group moderation ------------------------------------------------------

    // The Group Moderation tool counts a group's pending join requests from one page of 100 (it
    // shows "100+" beyond that) and the Logs tab narrows the audit log by date and user. Each is one
    // request to VRChat per request here: nothing pages on or reads the group on the side.
    [Test, Regressions.Pr(1963)]
    public async Task Pr_1963_Group_moderation_reads_and_the_transfer_cancel_cost_one_request_each()
    {
        await using var app = await VrcxScenario.StartAsync();
        var full = string.Join(',', Enumerable.Range(0, 100).Select(i => $$"""{"id":"gmem_{{i}}","groupId":"grp_budget_mod","userId":"usr_budget_asking_{{i}}","membershipStatus":"requested"}"""));
        app.Vrchat
            .Json("groups/grp_budget_mod/requests", $"[{full}]")
            .Json("groups/grp_budget_mod/auditLogs", """{"results":[],"hasNext":true}""");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        var requests = await app.GetJsonAsync(app.AccountPath("groups/grp_budget_mod/requests?n=100&offset=0&blocked=false"));
        await app.GetJsonAsync(app.AccountPath("groups/grp_budget_mod/audit-logs?n=100&offset=0&startDate=2026-06-01T00:00:00.000Z&endDate=2026-11-30T23:59:59.999Z&targetIds=usr_budget_target"));
        var cancelled = await app.Api.DeleteAsync(app.AccountPath("groups/grp_budget_mod/transfer"));

        await Assert.That(requests.GetArrayLength()).IsEqualTo(100);
        await Assert.That(cancelled.StatusCode).IsEqualTo(System.Net.HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.CountOf("GET", "groups/grp_budget_mod/requests")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "groups/grp_budget_mod/auditLogs")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("DELETE", "groups/grp_budget_mod/transfer")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(3);
    }

    // Opening the Group Moderation tool reads the account's groups and their permissions (the reads
    // of the instance options, where the original has the groups in its store; the account itself is
    // the copy the login kept), then one page of join requests for each group the account may manage
    // invites in, and none for the others.
    [Test, Regressions.Pr(1963)]
    public async Task Pr_1963_Opening_the_group_moderation_tool_costs_the_groups_and_one_page_a_manageable_group()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat
            .Json($"users/{app.AccountId}/groups", """[{"id":"gmem_a","groupId":"grp_budget_invites","name":"Invites"},{"id":"gmem_b","groupId":"grp_budget_view","name":"View"}]""")
            .Json($"users/{app.AccountId}/groups/permissions", """{"grp_budget_invites":["group-invites-manage"],"grp_budget_view":["group-members-viewall"]}""")
            .Json("groups/grp_budget_invites/requests", "[]");
        app.Vrchat.ClearRequests();

        var options = await app.GetJsonAsync(app.AccountPath("instances/options"));
        foreach (var group in options.GetProperty("groups").EnumerateArray())
        {
            if (!group.GetProperty("permissions").EnumerateArray().Any(p => p.GetString() is "*" or "group-invites-manage")) continue;
            await app.GetJsonAsync(app.AccountPath($"groups/{group.GetProperty("id").GetString()}/requests?n=100&offset=0&blocked=false"));
        }

        app.Vrchat.AssertNotCalled("GET", "auth/user");
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{app.AccountId}/groups")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{app.AccountId}/groups/permissions")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "groups/grp_budget_invites/requests")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(3);
    }

    // ---- pop-ups whose reads go out together -----------------------------------

    // The avatar pop-up asks for the avatar and the avatar moderations at once (OverlappingReadsTests):
    // still one of each an open, as when they went one after the other.
    [Test]
    public async Task Opening_an_avatar_popup_reads_the_avatar_and_the_avatar_moderations_once_each()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Avatar("avtr_budget_popup", "Popup");
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        for (var i = 0; i < 2; i++) await app.GetJsonAsync(app.AccountPath("avatars/avtr_budget_popup/details"));

        await Assert.That(app.Vrchat.CountOf("GET", "avatars/avtr_budget_popup")).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/avatarmoderations")).IsEqualTo(2);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(4);
    }

    // The sidebar's group instances read the groups the server has not seen a few at a time: one GET
    // groups/{id} for each, however many of their instances are open, and none once they are kept.
    [Test]
    public async Task The_sidebar_reads_each_unknown_group_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var instances = new JsonArray();
        foreach (var (group, n) in new[] { ("grp_budget_side_a", 1), ("grp_budget_side_a", 2), ("grp_budget_side_b", 3), ("grp_budget_side_c", 4), ("grp_budget_side_d", 5) })
        {
            app.Vrchat.Group(group, group);
            var location = $"wrld_budget_side:{n}~group({group})~groupAccessType(public)";
            instances.Add(new JsonObject { ["id"] = location, ["location"] = location, ["worldId"] = "wrld_budget_side", ["instanceId"] = location.Split(':')[1], ["ownerId"] = group, ["n_users"] = 1, ["capacity"] = 16 });
        }
        app.Vrchat.Json($"users/{app.AccountId}/instances/groups", new JsonObject { ["instances"] = instances }.ToJsonString());
        app.Vrchat.ClearRequests();

        var list = await app.GetJsonAsync(app.AccountPath("group-instances"));

        await Assert.That(list.GetArrayLength()).IsEqualTo(5);
        foreach (var group in new[] { "grp_budget_side_a", "grp_budget_side_b", "grp_budget_side_c", "grp_budget_side_d" })
            await Assert.That(app.Vrchat.CountOf("GET", $"groups/{group}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(5);
    }

    // ---- the avatar tags dialog's save over many avatars --------------------

    // The original's SetAvatarTagsDialog: one PUT avatars/{id} for each avatar, whose answer it
    // applies. No avatar is read back, and the list is not fetched again.
    [Test]
    public async Task Saving_tags_on_many_avatars_is_one_request_an_avatar()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        string[] ids = ["avtr_budget_a", "avtr_budget_b", "avtr_budget_c"];
        foreach (var id in ids) app.Vrchat.Avatar(id, id, a => a.Author(me.Id, "Me"));
        await app.LoginAsync();
        (await app.Api.GetAsync(app.AccountPath("avatars"))).EnsureSuccessStatusCode();
        app.Vrchat.ClearRequests();

        foreach (var id in ids)
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath($"avatars/{id}"), new { tags = new[] { "content_gore" } }), "save tags");
        (await app.Api.GetAsync(app.AccountPath("avatars"))).EnsureSuccessStatusCode();

        string[] calls;
        lock (app.Vrchat.Calls) calls = app.Vrchat.Calls.ToArray();
        await Assert.That(calls).IsEquivalentTo(ids.Select(id => $"PUT avatars/{id}"));
    }

    // ---- the safe avatar ----------------------------------------------------

    // Entering an instance that is not 18+ is one PUT avatars/{id}/select. The players who follow, a
    // resent batch and the next instance, with the avatar on by then, cost nothing; no avatar or
    // instance is read for it. A refusal is not asked again until the next instance.
    [Test]
    public async Task The_safe_avatar_costs_one_request_an_entry_and_none_while_it_is_on()
    {
        const string safe = "avtr_0a1b2c3d-1111-4222-8333-444455556667";
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        app.Vrchat.Avatar(safe, "Safe");
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { safeAvatarId = safe }), "save settings");
        await using var pc = await app.ConnectDesktopAsync("pc-budget-safe");
        var switcher = app.Services.GetRequiredService<VRCX.Common.Features.Avatars.SafeAvatarSwitcher>();
        app.Vrchat.ClearRequests();

        LogEntry[] Enter(int instance)
        {
            var at = app.Time.GetUtcNow();
            var location = $"wrld_budget_safe:{instance}~region(eu)";
            return [GameLog.LocationDestination(location).At(at), GameLog.Location(location, "Safe").At(at.AddMilliseconds(1)), GameLog.PlayerJoined("Me", app.AccountId).At(at.AddMilliseconds(2))];
        }
        async Task SendAsync(params LogEntry[] entries)
        {
            await pc.SendLogAsync(entries);
            await switcher.IdleAsync();
        }

        var refused = true;
        app.Vrchat.On("PUT", $"avatars/{safe}/select", _ => refused
            ? FakeVrchatApi.Error(HttpStatusCode.Forbidden, "no")
            : FakeVrchatApi.Ok(app.Vrchat.Me!.Set("currentAvatar", safe).Json));
        var first = Enter(1);
        await SendAsync(first);
        await SendAsync(GameLog.PlayerJoined("Me", app.AccountId));
        for (var i = 0; i < 5; i++) await SendAsync(GameLog.PlayerJoined($"Guest {i}", $"usr_budget_safe{i}"));
        await SendAsync(first);
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(new[] { $"PUT avatars/{safe}/select" });

        refused = false;
        await SendAsync(Enter(2));
        await SendAsync(Enter(3));
        await Assert.That(app.Vrchat.Calls).IsEquivalentTo(Enumerable.Repeat($"PUT avatars/{safe}/select", 2));
    }

    // ---- the Explore Instances page -----------------------------------------

    // The original's useExploreInstances (upstream 0ab47294): opening the page is one infoPush for
    // the shelves and one content page for the shelf it lands on; another tab is one page of that
    // shelf; Load more is one page with the cursor. A card is drawn from what the page carries and
    // the friends already known, so no instance, world, group or friend is asked about, however
    // many instances a shelf lists and wherever the account's friends are.
    [Test]
    public async Task Exploring_instances_costs_the_shelf_list_and_one_request_a_page()
    {
        await using var app = await VrcxScenario.StartAsync();
        static System.Text.Json.Nodes.JsonObject Instance(int index) => new()
        {
            ["id"] = $"wrld_budget_explore_{index}:{index}~group(grp_budget_explore)~groupAccessType(public)",
            ["location"] = $"wrld_budget_explore_{index}:{index}~group(grp_budget_explore)~groupAccessType(public)",
            ["world"] = new System.Text.Json.Nodes.JsonObject { ["name"] = $"World {index}" },
            ["ownerId"] = "grp_budget_explore",
            ["ownerName"] = "Explorers",
            ["userCount"] = 10,
            ["capacity"] = 40,
        };
        app.Vrchat.ContentShelf("ip_budget_popular", "Popular", pageSize: 3);
        app.Vrchat.ContentShelf("ip_budget_events", "Events", kind: "calendarDiscover");
        app.Vrchat.ShelfContent("ip_budget_popular", Enumerable.Range(0, 8).Select(Instance).ToArray());
        app.Vrchat.ShelfContent("ip_budget_events", new System.Text.Json.Nodes.JsonObject { ["id"] = "cal_budget_1", ["ownerId"] = "grp_budget_explore", ["title"] = "Meetup" });
        // Friends in the very instances the shelf lists: who is there is read from the friends the server already has.
        for (var i = 0; i < 4; i++)
            app.Vrchat.Friend($"usr_budget_explorer_{i}", $"Explorer {i}", u => u.OnlineAt("wrld_budget_explore_0:0~group(grp_budget_explore)~groupAccessType(public)"));
        await app.LoginAsync();
        app.Vrchat.ClearRequests();

        await app.GetJsonAsync(app.AccountPath("explore/shelves"));
        var first = await app.GetJsonAsync(app.AccountPath("explore/shelves/ip_budget_popular/content"));
        await app.GetJsonAsync(app.AccountPath($"explore/shelves/ip_budget_popular/content?n=3&nextCursor={first.GetProperty("nextCursor").GetString()}"));
        await app.GetJsonAsync(app.AccountPath("explore/shelves/ip_budget_events/content"));
        await app.GetJsonAsync(app.AccountPath("friends"));

        string[] calls = [.. app.Vrchat.Calls];
        await Assert.That(calls).IsEquivalentTo(
        [
            "GET infoPush?require=content-shelf&include=user-all&discover=true",
            "GET infoPush/ip_budget_popular/content?n=5&languageCode=en",
            "GET infoPush/ip_budget_popular/content?n=3&languageCode=en&nextCursor=cursor_5",
            "GET infoPush/ip_budget_events/content?n=5&languageCode=en",
        ]);
    }

    // Upstream 0eff8ee2 holds Edit Group's links and languages to the config the original keeps
    // cached. The server reads it only for an edit past VRChat's default of three, so a save of an
    // ordinary group is the one PUT the original sends.
    [Test]
    public async Task An_ordinary_group_edit_reads_no_config()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("PUT", "groups/grp_budget", """{"id":"grp_budget","name":"Edited"}""");
        await app.LoginAsync(sync: false);
        app.Vrchat.ClearRequests();

        for (var i = 0; i < 3; i++)
        {
            var saved = await app.Api.PutAsJsonAsync(app.AccountPath("groups/grp_budget"),
                new { name = "Edited", shortCode = "EDIT", joinState = "open", links = new[] { "https://a", "https://b", "https://c" }, languages = new[] { "eng", "jpn", "kor" } });
            await Assert.That(saved.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        await Assert.That(app.Vrchat.CountOf("PUT", "groups/grp_budget")).IsEqualTo(3);
        app.Vrchat.AssertNotCalled("GET", "config");
    }

    // Upstream 71e5dce7 reads the emoji and sticker lists from the inventory, page by page as its
    // fetchAllInventoryItems does: an open is the pages up to the first empty one, and nothing else.
    // The Inventory tab's filtered list is the same, plus the global items when it is not archived.
    [Test]
    public async Task An_emoji_list_or_inventory_tab_open_reads_its_pages_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var full = "{\"data\":[" + string.Join(",", Enumerable.Range(0, 100).Select(i => $"{{\"id\":\"inv_{i}\",\"flags\":[\"ugc\"]}}")) + "]}";
        app.Vrchat
            .Json("inventory?n=100&offset=0&order=newest&types=emoji&archived=false", full)
            .Json("inventory?n=100&offset=100&order=newest&types=emoji&archived=false", """{"data":[]}""")
            .Json("inventory?n=100&offset=0&order=newest&notFlags=ugc&archived=false&types=bundle", """{"data":[]}""")
            .Json("inventory/global", "[]");
        await app.LoginAsync(sync: false);
        app.Vrchat.ClearRequests();

        var emojis = await app.GetJsonAsync(app.AccountPath("gallery/items/emoji"));
        await app.GetJsonAsync(app.AccountPath("inventory?type=bundle&archived=false"));

        await Assert.That(emojis.GetArrayLength()).IsEqualTo(100);
        await Assert.That(app.Vrchat.CountOf("GET", "inventory")).IsEqualTo(3);
        await Assert.That(app.Vrchat.CountOf("GET", "inventory/global")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "files")).IsEqualTo(0);
    }

    // ---- VRChat's Retry-After across a restart ---------------------------------

    // VRChat answered 429 with a Retry-After and the server restarted: the new process asked again at
    // once. The pause is kept in Redis; the next run sends nothing until it has passed. It is the pause
    // upstream holds within one process, so no request is added and none is paced differently.
    [Test]
    public async Task A_retry_after_pause_survives_a_restart_and_no_request_goes_out_before_it_ends()
    {
        await using var app = await VrcxScenario.StartAsync();
        var store = app.Services.GetRequiredService<VRCX.Vrchat.IRetryAfterStore>();
        var redis = app.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        try
        {
            new VRCX.Vrchat.VrchatRatePolicy([], store: store).Pause(TimeSpan.FromMilliseconds(1500));

            var restarted = new VRCX.Vrchat.VrchatRatePolicy([]);
            restarted.UseStore(store);
            var calls = 0;
            using var client = VRCX.Vrchat.VrchatApiClient.Create(inner: new CountingHandler(() => Interlocked.Increment(ref calls)), rates: restarted);
            var request = client.GetUserAsync("usr_after_restart");
            await Task.Delay(500);
            await Assert.That(calls).IsEqualTo(0);

            await request;
            await Assert.That(calls).IsEqualTo(1);
        }
        finally
        {
            await redis.GetDatabase().KeyDeleteAsync("vrcx:vrchat:retry-after-until");
        }
    }

    private sealed class CountingHandler(Func<int> counted) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            counted();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"usr_after_restart","displayName":"x"}""", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
