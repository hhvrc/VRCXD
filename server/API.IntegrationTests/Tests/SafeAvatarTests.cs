using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Avatars;
using VRCX.Common.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The account's safe avatar: worn when its own game enters an instance that is not 18+, once, and
// only for a join that just happened.
public sealed class SafeAvatarTests
{
    private const string Safe = "avtr_0a1b2c3d-1111-4222-8333-444455556666";
    private const string Select = $"avatars/{Safe}/select";
    private const string Open = "wrld_safe:1~region(eu)";
    private const string Gated = "wrld_safe:2~group(grp_safe)~groupAccessType(public)~ageGate~region(eu)";
    private const string Other = "usr_safe_other";

    private static async Task<VrcxScenario> StartAsync(string? safeAvatar = Safe)
    {
        var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        app.Vrchat.Avatar(Safe, "Safe");
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        var account = await db.Accounts.SingleAsync(a => a.UserId == app.AccountId);
        account.Settings = account.Settings with { SafeAvatarId = safeAvatar };
        await db.SaveChangesAsync();
        return app;
    }

    private static LogEntry[] Enter(VrcxScenario app, string location) =>
        [GameLog.LocationDestination(location), GameLog.Location(location, "World"), GameLog.PlayerJoined("Me", app.AccountId)];

    private static async Task<int> SwapsAsync(VrcxScenario app)
    {
        await app.Services.GetRequiredService<SafeAvatarSwitcher>().IdleAsync();
        return app.Vrchat.CountOf("PUT", Select);
    }

    [Test]
    public async Task Entering_an_instance_that_is_not_18_plus_wears_the_safe_avatar_and_records_it()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-safe");

        await pc.SendLogAsync(Enter(app, Open));

        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Accounts.SingleAsync(a => a.UserId == app.AccountId)).CurrentAvatarId).IsEqualTo(Safe);
    }

    [Test]
    public async Task Only_the_accounts_own_join_counts_as_entering()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-safe-confirm");

        await pc.SendLogAsync(GameLog.Location(Open, "World"), GameLog.PlayerJoined("Guest", "usr_safe_guest"));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);

        await pc.SendLogAsync(GameLog.PlayerJoined("Me", app.AccountId));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
    }

    [Test]
    public async Task An_age_gated_instance_is_left_alone_by_its_tag_or_by_what_vrchat_said_of_it()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-safe-gated");
        await pc.SendLogAsync(Enter(app, Gated));

        // The next one's tag does not say it, but VRChat's API did.
        await pc.SendLogAsync(GameLog.Location(Open, "World"));
        await using (var db = app.CreateDbContext())
        {
            (await db.Instances.SingleAsync(i => i.Location == Open)).AgeGate = true;
            await db.SaveChangesAsync();
        }
        await pc.SendLogAsync(GameLog.PlayerJoined("Me", app.AccountId));

        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);
    }

    [Test]
    [Arguments("private")]
    [Arguments("private:private")]
    [Arguments("private:1")]
    [Arguments("traveling")]
    [Arguments("offline")]
    [Arguments("local:1")]
    [Arguments("wrld_safe")]
    [Arguments("")]
    public async Task A_placeholder_does_not_say_that_an_instance_is_open_to_all_ages(string location) =>
        await Assert.That(SafeAvatarSwitcher.IsOpenToAllAges(location, storedAgeGate: false)).IsFalse();

    [Test]
    public async Task A_pipeline_gap_makes_an_already_worn_avatar_uncertain_until_the_matching_sync_finishes()
    {
        await using var app = await StartAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath(Select), null), "wear it by hand");
        var switcher = app.Services.GetRequiredService<SafeAvatarSwitcher>();
        var id = app.AccountId!;
        switcher.Disconnected(id);
        var old = switcher.Gap(id);
        switcher.Disconnected(id);
        switcher.CaughtUp(id, old);
        app.Vrchat.ClearRequests();
        await using var pc = await app.ConnectDesktopAsync("pc-gap");
        await pc.SendLogAsync(Enter(app, Open));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
        switcher.CaughtUp(id, switcher.Gap(id));
        await pc.SendLogAsync(Enter(app, "wrld_safe:3~region(eu)"));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
    }

    [Test]
    public async Task Without_a_safe_avatar_or_with_it_on_already_nothing_is_sent()
    {
        await using var app = await StartAsync(safeAvatar: null);
        await using var pc = await app.ConnectDesktopAsync("pc-safe-off");
        await pc.SendLogAsync(Enter(app, Open));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { safeAvatarId = Safe }), "save settings");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath(Select), null), "wear it by hand");
        app.Vrchat.ClearRequests();
        await pc.SendLogAsync(Enter(app, "wrld_safe:3~region(eu)"));

        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);
    }

    [Test]
    public async Task An_old_join_and_one_from_before_the_server_started_are_not_acted_on()
    {
        await using var app = await StartAsync();
        await using (var pc = await app.ConnectDesktopAsync("pc-safe-old"))
        {
            var old = app.Time.GetUtcNow() - TimeSpan.FromMinutes(10);
            await pc.SendLogAsync(GameLog.Location(Open, "World").At(old), GameLog.PlayerJoined("Me", app.AccountId).At(old.AddSeconds(5)));
        }
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);

        // Recent enough by its age, but logged while the server was down.
        await app.RestartAsync();
        await using var again = await app.ConnectDesktopAsync("pc-safe-old");
        var missed = app.Time.GetUtcNow() - TimeSpan.FromSeconds(30);
        await again.SendLogAsync(GameLog.LocationDestination(Open).At(missed), GameLog.Location(Open, "World").At(missed), GameLog.PlayerJoined("Me", app.AccountId).At(missed));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);

        // The next one is live again.
        await again.SendLogAsync(Enter(app, "wrld_safe:4~region(eu)"));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
    }

    [Test]
    public async Task A_batch_that_passes_through_an_instance_swaps_only_for_where_it_ends()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-safe-through");

        await pc.SendLogAsync([.. Enter(app, Open), .. Enter(app, Gated)]);

        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);
    }

    [Test]
    public async Task Of_two_accounts_on_one_pc_only_the_one_that_entered_is_swapped()
    {
        await using var app = await StartAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = Other, DisplayName = "Other", Status = "active" });
            db.Accounts.Add(new Account { UserId = Other, LoggedInAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-safe-two");
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").InFile("a.txt"),
            GameLog.Location(Gated, "World").InFile("a.txt"),
            GameLog.PlayerJoined("Me", app.AccountId).InFile("a.txt"),
            GameLog.UserAuthenticated(Other, "Other").InFile("b.txt"),
            GameLog.Location(Open, "World").InFile("b.txt"),
            GameLog.PlayerJoined("Other", Other).InFile("b.txt"));
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);

        // The first account's game goes there too: its own join, in its own log.
        await pc.SendLogAsync([.. Enter(app, Open).Select(e => e.InFile("a.txt"))]);
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
    }

    // SendLogAsync returns with the batch's acknowledgement, so it would time out here if the ingest
    // waited for VRChat. Leaving then gives the swap up.
    [Test]
    public async Task A_slow_vrchat_does_not_hold_up_the_log_and_leaving_gives_the_swap_up()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-safe-slow");
        var hold = app.Vrchat.Hold("PUT", Select);

        await pc.SendLogAsync(Enter(app, Open));
        await hold.Arrived;
        await pc.SendLogAsync(Enter(app, Gated));

        await app.Services.GetRequiredService<SafeAvatarSwitcher>().IdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        hold.Release();
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Accounts.SingleAsync(a => a.UserId == app.AccountId)).CurrentAvatarId).IsNotEqualTo(Safe);
    }

    [Test]
    public async Task A_join_replayed_on_the_new_connection_swaps_once_even_if_the_old_socket_sent_it()
    {
        await using var app = await StartAsync();
        await using var old = await app.ConnectDesktopAsync("pc-safe-replay");
        await using var current = await app.ConnectDesktopAsync("pc-safe-replay");
        // SendLogAsync timestamps undated lines on each send. A replay keeps the original
        // timestamps, even if the new socket sends them before selection has finished.
        var joined = app.Time.GetUtcNow();
        var batch = Enter(app, Open).Select(line => line.At(joined)).ToArray();
        await old.SendLogAsync(batch);
        await Assert.That(await SwapsAsync(app)).IsEqualTo(0);
        var hold = app.Vrchat.Hold("PUT", Select);
        try
        {
            await current.SendLogAsync(batch);
            await hold.Arrived;
            await current.SendLogAsync(batch);
        }
        finally
        {
            hold.Release();
        }
        await Assert.That(await SwapsAsync(app)).IsEqualTo(1);
    }

    // The agent reconnected, and the socket it had is still open with a batch to work through. That one's
    // idea of where the game is must neither give up the new connection's swap nor take its place.
    [Test]
    public async Task A_replaced_connection_does_not_give_up_or_replace_the_swap_of_the_one_that_replaced_it()
    {
        await using var app = await StartAsync();
        await using var replaced = await app.ConnectDesktopAsync("pc-safe-replaced");
        var hold = app.Vrchat.Hold("PUT", Select);
        await replaced.SendLogAsync(Enter(app, Open));
        await hold.Arrived;

        await using var pc = await app.ConnectDesktopAsync("pc-safe-replaced");
        await pc.SendLogAsync(Enter(app, "wrld_safe:5~region(eu)"));
        // By its own session the game was still in the first instance, and now enters one that is 18+.
        await replaced.SendLogAsync(Enter(app, Gated));

        hold.Release();
        await app.Services.GetRequiredService<SafeAvatarSwitcher>().IdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Accounts.SingleAsync(a => a.UserId == app.AccountId)).CurrentAvatarId).IsEqualTo(Safe);
    }

    [Test]
    public async Task The_setting_takes_an_avatar_id_and_is_turned_off_with_an_empty_one()
    {
        await using var app = await StartAsync(safeAvatar: null);
        var path = app.AccountPath("settings");
        async Task<string?> SaveAsync(string? id)
        {
            var response = await app.Api.PutAsJsonAsync(path, new { safeAvatarId = id });
            await VrcxScenario.EnsureSuccessAsync(response, "save");
            return (await app.GetJsonAsync(path)).TryGetProperty("safeAvatarId", out var saved) && saved.ValueKind == JsonValueKind.String ? saved.GetString() : null;
        }

        await Assert.That(await SaveAsync($" avtr_{Safe[5..].ToUpperInvariant()} ")).IsEqualTo(Safe);
        foreach (var bad in new[] { "avtr_cmd", Safe[5..], $"{Safe}/select", $"usr_{Safe[5..]}", $"avtr_{{{Safe[5..]}}}" })
        {
            var (status, type) = await VrcxScenario.ProblemAsync(app.Api.PutAsJsonAsync(path, new { safeAvatarId = bad }));
            await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(type).IsEqualTo("Settings.InvalidSafeAvatar");
        }
        await Assert.That((await app.GetJsonAsync(path)).GetProperty("safeAvatarId").GetString()).IsEqualTo(Safe);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(path, new { discordActive = false }), "save older settings");
        await Assert.That((await app.GetJsonAsync(path)).GetProperty("safeAvatarId").GetString()).IsEqualTo(Safe);
        await Assert.That(await SaveAsync("")).IsNull();
        await Assert.That(await SaveAsync(Safe)).IsEqualTo(Safe);
        await Assert.That(await SaveAsync(null)).IsNull();
        await Assert.That(app.Vrchat.CountOf("PUT", Select)).IsEqualTo(0);
    }
}
