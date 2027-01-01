using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.LegacyImport;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The import check: the original's feed rows read against what this server recorded, paired one to
// one, with nothing written. The ids are made up.
public sealed class LegacyCompareTests
{
    private const string Me = "usr_aaaaaaaa-0000-4000-8000-000000000001";
    private const string Other = "usr_bbbbbbbb-0000-4000-8000-000000000002";
    private const string Alice = "usr_alice";
    private const string Bob = "usr_bob";
    private const string Carol = "usr_carol";
    private const string Here = "wrld_club:777~friends(usr_host)~region(eu)";
    private const string There = "wrld_bar:12~region(eu)";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Delayed_status_and_avatar_changes_pair_once_without_hiding_repeated_changes_days_later(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var start = Second(app.Time.GetUtcNow().AddDays(-4));
        using var fixture = Fixture.Create(start, Me);
        var prefix = fixture.Prefixes[0];
        foreach (var (file, server) in new[] { (0, 0), (60, 112), (65, 1500), (3000, 3000) })
        {
            var at = Iso(start.AddMinutes(file));
            var seen = Iso(start.AddMinutes(server));
            fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{at}', '{Alice}', 'Alice', 'busy', 'working', 'active', '')");
            await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description) VALUES ('{Alice}', '{seen}', 'busy', 'working', 'active', '')");
            fixture.Run($"INSERT INTO {prefix}_feed_avatar (created_at, user_id, current_avatar_image_url, previous_current_avatar_image_url) VALUES ('{at}', '{Alice}', 'fox', 'cat')");
            await Server(app, $"INSERT INTO user_avatar_changes (user_id, changed_at, image_url, previous_image_url) VALUES ('{Alice}', '{seen}', 'fox', 'cat')");
        }

        var report = await CompareAsync(app, fixture.Path);
        foreach (var target in new[] { "user_status_changes", "user_avatar_changes" })
        {
            var table = report.Comparisons.Single(c => c.Target == target);
            await Assert.That(table.MatchedByContent).IsEqualTo(1);
            await Assert.That(table.Matched).IsEqualTo(2);
            await Assert.That(table.ClockOffsetMs).IsEqualTo(0);
            await Assert.That(table.OnlyInFile).IsEqualTo(1);
            await Assert.That(table.OnlyOnServer).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Rows_are_paired_one_to_one_and_each_class_is_counted(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me, Other);
        // Both accounts logged the same Alice coming online; the server recorded it once, 3 s later.
        foreach (var prefix in fixture.Prefixes)
            fixture.Run($"INSERT INTO {prefix}_feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', 'Alice', 'Online', '{Here}', 'Club', NULL, '')");
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_state, display_name) VALUES ('{Alice}', '{Iso(t0.AddHours(1).AddSeconds(3))}', 'online'::presence_kind, '{Here}', 'offline'::user_state, 'Alice')");
        // A move both saw, but the stay lasted a minute longer by the original's count.
        fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES ('{Iso(t0.AddHours(2))}', '{Bob}', 'Bob', '{There}', 'Bar', '{Here}', 3600000, '')");
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_location, previous_state, duration_at_previous) VALUES ('{Bob}', '{Iso(t0.AddHours(2).AddSeconds(3))}', 'location'::presence_kind, '{There}', '{Here}', 'online'::user_state, '00:59:00')");
        // Only the server saw Carol; only the file saw Bob go offline.
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_state) VALUES ('{Carol}', '{Iso(t0.AddHours(3))}', 'online'::presence_kind, '{Here}', 'offline'::user_state)");
        fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name) VALUES ('{Iso(t0.AddHours(4))}', '{Bob}', 'Bob', 'Offline', '{There}', 'Bar', 600000, '')");
        // The window ends ten minutes before the older newest row: a file row 5 minutes before the server's last is not judged.
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_state) VALUES ('{Carol}', '{Iso(t0.AddDays(2))}', 'online'::presence_kind, '{Here}', 'offline'::user_state)");
        fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name) VALUES ('{Iso(t0.AddDays(2).AddMinutes(-5))}', '{Alice}', 'Alice', 'Online', '{There}', 'Bar', NULL, '')");

        var report = await CompareAsync(app, fixture.Path);

        await Assert.That(report.LiveComparisons.Count).IsEqualTo(0);
        await Assert.That(report.Notes.Any(n => n.Contains("Live comparison unavailable"))).IsTrue();
        var presence = report.Comparisons.Single(c => c.Target == "presence_events");
        await Assert.That(presence.Matched).IsEqualTo(1);
        await Assert.That(presence.Differs).IsEqualTo(1);
        await Assert.That(presence.Columns["duration"]).IsEqualTo(1);
        await Assert.That(presence.OnlyInFile).IsEqualTo(1);
        await Assert.That(presence.OnlyOnServer).IsEqualTo(1);
        await Assert.That(presence.Folded).IsEqualTo(1);
        await Assert.That(presence.FileOutsideWindow).IsEqualTo(1);
        await Assert.That(presence.ClockOffsetMs).IsEqualTo(3000);
        await Assert.That(presence.SampleOnlyInFile.Single().UserId).IsEqualTo(Bob);
        await Assert.That(presence.SampleOnlyOnServer.Single().UserId).IsEqualTo(Carol);
        await Assert.That(presence.SampleDiffers.Single().Differing).IsEquivalentTo(["duration"], TUnit.Assertions.Enums.CollectionOrdering.Any);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_field_one_side_does_not_hold_is_not_a_difference_but_a_changed_one_is(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        // The file never held the previous description; the server did, and the names differ in case only by being absent.
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', NULL, 'busy', 'working', 'active', NULL)");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description, display_name) VALUES ('{Alice}', '{Iso(t0.AddHours(1))}', 'busy', 'working', 'active', 'was here', 'Alice')");
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(2))}', '{Alice}', 'Alice', 'busy', 'in a meeting', 'busy', 'working')");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description, display_name) VALUES ('{Alice}', '{Iso(t0.AddHours(2))}', 'busy', 'in a meeting!', 'busy', 'working', 'Alice')");
        // A last row on each side, so the window reaches the rows above.
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(5))}', '{Bob}', 'Bob', 'active', '', 'busy', '')");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description, display_name) VALUES ('{Bob}', '{Iso(t0.AddHours(5))}', 'active', '', 'busy', '', 'Bob')");

        var status = (await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target == "user_status_changes");

        // The last row of each side is the window's end, which is left alone.
        await Assert.That(status.Matched).IsEqualTo(1);
        await Assert.That(status.Differs).IsEqualTo(1);
        await Assert.That(status.FileOutsideWindow).IsEqualTo(1);
        await Assert.That(status.Columns.Keys).IsEquivalentTo(["status_description"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(status.OnlyInFile).IsEqualTo(0);
        await Assert.That(status.OnlyOnServer).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Bio_changes_seen_days_apart_match_once_by_user_and_complete_transition_after_time_pairing(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-7));
        using var fixture = Fixture.Create(t0, Me);
        void FileBio(int hour, string user, string bio) =>
            fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_bio (created_at, user_id, display_name, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{Iso(t0.AddHours(hour))}', '{user}', 'Friend', '{bio}', 'before', '[]', '[]')");
        Task ServerBio(int hour, string user, string bio, string previous = "before", string links = "", int seconds = 0) =>
            Server(app, $"INSERT INTO user_bio_changes (user_id, changed_at, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{user}', '{Iso(t0.AddHours(hour).AddSeconds(seconds))}', '{bio}', '{previous}', ARRAY[]::text[], ARRAY[{links}]::text[])");

        await ServerBio(0, Alice, "earlier");
        FileBio(1, Alice, "later");
        FileBio(2, Alice, "later");
        FileBio(3, Alice, "earlier");
        FileBio(4, Bob, "other");
        FileBio(5, Alice, "links");
        FileBio(6, Alice, "previous");
        await ServerBio(71, Carol, "other");
        await ServerBio(72, Alice, "later");
        await ServerBio(73, Alice, "links", links: "'https://example.invalid'");
        await ServerBio(74, Alice, "previous", previous: "different");
        // The matching content cannot take this row away from its timestamp partner.
        FileBio(75, Alice, "changed");
        await ServerBio(75, Alice, "later", seconds: 2);
        FileBio(96, Alice, "end");
        await ServerBio(96, Alice, "end");

        var bio = (await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target == "user_bio_changes");

        await Assert.That(bio.Matched).IsEqualTo(2);
        await Assert.That(bio.MatchedByContent).IsEqualTo(2);
        await Assert.That(ComparisonReport.ToMarkdown(new ImportReport { Comparisons = { bio } })).Contains("2 bio changes matched by content");
        await Assert.That(bio.ClockOffsetMs).IsEqualTo(2000);
        await Assert.That(bio.Differs).IsEqualTo(1);
        await Assert.That(bio.OnlyInFile).IsEqualTo(4);
        await Assert.That(bio.OnlyOnServer).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_check_writes_nothing_and_a_second_run_says_the_same(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        fixture.Run($"INSERT INTO {prefix}_feed_bio (created_at, user_id, display_name, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', 'Alice', 'hi', '', '[\"https://example.invalid/a\"]', '[]')");
        fixture.Run($"INSERT INTO {prefix}_feed_avatar (created_at, user_id, display_name, owner_id, avatar_name, current_avatar_image_url, current_avatar_thumbnail_image_url, previous_current_avatar_image_url, previous_current_avatar_thumbnail_image_url) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', 'Alice', '{Bob}', 'Fox', 'https://example.invalid/fox.png', 'https://example.invalid/fox-t.png', '', '')");
        await Server(app, $"INSERT INTO user_bio_changes (user_id, changed_at, bio, bio_links, previous_bio, previous_bio_links, display_name) VALUES ('{Alice}', '{Iso(t0.AddHours(1).AddSeconds(2))}', 'hi', ARRAY['https://example.invalid/a'], '', ARRAY[]::text[], 'Alice')");
        var before = await CountsAsync(app);

        var first = await CompareAsync(app, fixture.Path);
        var second = await CompareAsync(app, fixture.Path);

        await Assert.That(await CountsAsync(app)).IsEquivalentTo(before);
        await Assert.That(first.Comparisons.Single(c => c.Target == "user_bio_changes").Differs).IsEqualTo(0);
        await Assert.That(first.Comparisons.Select(c => (c.Target, c.Matched, c.Differs, c.OnlyInFile, c.OnlyOnServer)))
            .IsEquivalentTo(second.Comparisons.Select(c => (c.Target, c.Matched, c.Differs, c.OnlyInFile, c.OnlyOnServer)));
        // The server holds no avatar change, so there is nothing to compare that table with, and the report says so.
        await Assert.That(first.Comparisons.Single(c => c.Target == "user_avatar_changes").Notes.Single()).Contains("no rows");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_report_is_made_as_json_and_as_markdown_with_the_samples(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', 'Alice', 'busy', 'a', 'active', '')");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description) VALUES ('{Alice}', '{Iso(t0.AddHours(1))}', 'busy', 'b', 'active', '')");
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(3))}', '{Bob}', 'Bob', 'busy', '', 'active', '')");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description) VALUES ('{Carol}', '{Iso(t0.AddHours(5))}', 'busy', '', 'active', '')");

        var report = await CompareAsync(app, fixture.Path);
        var json = System.Text.Json.JsonDocument.Parse(ComparisonReport.ToJson(report));
        var markdown = ComparisonReport.ToMarkdown(report);

        var status = json.RootElement.GetProperty("comparisons").EnumerateArray().Single(c => c.GetProperty("target").GetString() == "user_status_changes");
        await Assert.That(status.GetProperty("differs").GetInt64()).IsEqualTo(1);
        await Assert.That(status.GetProperty("sampleDiffers")[0].GetProperty("differing")[0].GetString()).IsEqualTo("status_description");
        await Assert.That(markdown).Contains("| `user_status_changes` |");
        await Assert.That(markdown).Contains("status_description file `a` server `b`");
        await Assert.That(markdown).Contains(Alice);
        await Assert.That(markdown).Contains("do not commit");
    }

    private static LegacyImportOptions Import(VrcxScenario app, string path, Action<Dictionary<string, OverwriteChoice>>? overwrite = null, params string[] skip)
    {
        var choices = new Dictionary<string, OverwriteChoice>();
        overwrite?.Invoke(choices);
        return LegacyScenario.Options(app, path) with { Overwrite = choices, SkipTables = skip.ToHashSet() };
    }

    private static Task<List<(string Description, string? Previous)>> StatusRowsAsync(VrcxScenario app) =>
        LegacyScenario.RowsAsync<(string Description, string? Previous)>(app, "SELECT status_description, previous_status_description FROM user_status_changes ORDER BY id",
            r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));

    private static async Task<(VrcxScenario App, Fixture Fixture)> OneDifferingStatusAsync(bool local)
    {
        var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        // The same change, noted differently by the two apps in two columns.
        fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddHours(1))}', '{Alice}', 'Alice', 'busy', 'from the file', 'active', 'file before')");
        await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description) VALUES ('{Alice}', '{Iso(t0.AddHours(1))}', 'busy', 'on the server', 'active', 'server before')");
        return (app, fixture);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_overwrite_changes_only_the_chosen_columns_and_reports_the_old_values(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;

        var report = await LegacyImporter.RunAsync(Import(app, fixture.Path, c => c["user_status_changes"] = new OverwriteChoice(["status_description"], "user_status_changes")));

        // One row, as before: the overwritten one counts as present, so the file's version is not added next to it.
        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("from the file", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var changed = report.Overwritten.Single();
        await Assert.That(changed.Column).IsEqualTo("status_description");
        await Assert.That(changed.Old).IsEqualTo("on the server");
        await Assert.That(changed.New).IsEqualTo("from the file");
        await Assert.That(report.Tables.Single(t => t.Target == "user_status_changes").Updated).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Repeating_a_confirmed_overwrite_finds_nothing_left_to_change(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;
        var import = Import(app, fixture.Path, c => c["user_status_changes"] = new OverwriteChoice(["status_description"], "user_status_changes"));

        await Assert.That((await LegacyImporter.RunAsync(import)).Overwritten.Count).IsEqualTo(1);
        var again = await LegacyImporter.RunAsync(import);

        await Assert.That(again.Overwritten.Count).IsEqualTo(0);
        await Assert.That(again.Tables.Single(t => t.Target == "user_status_changes").Updated).IsEqualTo(0);
        await Assert.That(again.Tables.Sum(t => t.Inserted ?? 0)).IsEqualTo(0);
        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("from the file", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // LegacyAvatarComparisonTests holds the pairing itself. This runs it on stored rows, where the
    // wrong partner would give one switch the name of another.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Rapid_avatar_switches_overwrite_the_row_with_the_same_transition_and_are_not_added_again(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        void File(int seconds, string previous, string image, string name) =>
            fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_avatar (created_at, user_id, display_name, avatar_name, current_avatar_image_url, previous_current_avatar_image_url) VALUES ('{Iso(t0.AddSeconds(seconds))}', '{Alice}', 'Alice', '{name}', '{image}', '{previous}')");
        Task Stored(int seconds, string previous, string image, string name) =>
            Server(app, $"INSERT INTO user_avatar_changes (user_id, changed_at, avatar_name, image_url, previous_image_url) VALUES ('{Alice}', '{Iso(t0.AddSeconds(seconds))}', '{name}', '{image}', '{previous}')");
        // Two switches end at b and the server saw only the second. The last one on each side ends the window.
        File(0, "a", "b", "first"); File(10, "c", "b", "second"); File(20, "b", "d", "third"); File(3600, "d", "e", "last");
        await Stored(12, "c", "b", "old"); await Stored(21, "b", "d", "third"); await Stored(3600, "d", "e", "last");

        var compared = (await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target == "user_avatar_changes");
        await Assert.That((compared.Matched, compared.Differs, compared.OnlyInFile, compared.OnlyOnServer)).IsEqualTo((1L, 1L, 1L, 0L));
        await Assert.That(compared.SampleOnlyInFile.Single().File["avatar_name"]).IsEqualTo("first");

        var import = Import(app, fixture.Path, c => c["user_avatar_changes"] = new OverwriteChoice(["avatar_name"], "user_avatar_changes"));
        var changed = (await LegacyImporter.RunAsync(import)).Overwritten.Single();
        await Assert.That((changed.Old, changed.New)).IsEqualTo(((string?)"old", "second"));
        await Assert.That((await LegacyImporter.RunAsync(import)).Overwritten.Count).IsEqualTo(0);
        await Assert.That(await LegacyScenario.RowsAsync(app, "SELECT avatar_name FROM user_avatar_changes ORDER BY changed_at", r => r.GetString(0)))
            .IsEquivalentTo(["second", "third", "last"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // SQLite keeps a duration as text, where "1.02:00:00" sorts before "23:00:00". The longer of
    // the two times must still win, and the comparison must read both forms alike.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Durations_over_a_day_are_stored_compared_and_merged_by_length(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        var longer = TimeSpan.FromHours(26);
        var milliseconds = (long)longer.TotalMilliseconds;
        fixture.Run($"INSERT INTO {prefix}_avatar_history (avatar_id, created_at, time) VALUES ('avtr_long', '{Iso(t0)}', {milliseconds})");
        fixture.Run($"INSERT INTO {prefix}_feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES ('{Iso(t0)}', '{Bob}', 'Bob', '{There}', 'Bar', '{Here}', {milliseconds}, '')");
        async Task<TimeSpan> WornAsync()
        {
            await using var db = app.CreateDbContext();
            return (await db.AvatarUsages.SingleAsync(u => u.AvatarId == "avtr_long")).TimeSpent;
        }
        async Task WearAsync(TimeSpan time)
        {
            await using var db = app.CreateDbContext();
            (await db.AvatarUsages.SingleAsync(u => u.AvatarId == "avtr_long")).TimeSpent = time;
            await db.SaveChangesAsync();
        }

        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        await Assert.That(await WornAsync()).IsEqualTo(longer);
        await using (var db = app.CreateDbContext())
            await Assert.That((await db.PresenceEvents.SingleAsync(p => p.UserId == Bob)).DurationAtPrevious).IsEqualTo(longer);
        var usages = (await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target == "avatar_usages");
        await Assert.That((usages.Matched, usages.Differs)).IsEqualTo((1L, 0L));

        await WearAsync(TimeSpan.FromHours(23));
        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        await Assert.That(await WornAsync()).IsEqualTo(longer);
        await WearAsync(TimeSpan.FromHours(240));
        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        await Assert.That(await WornAsync()).IsEqualTo(TimeSpan.FromHours(240));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Without_a_choice_nothing_on_the_server_is_overwritten(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;

        var report = await LegacyImporter.RunAsync(Import(app, fixture.Path));

        // Add what is missing: the server's row stays as it was, and the file's differing version is added beside it.
        var rows = await StatusRowsAsync(app);
        await Assert.That(rows.Select(r => r.Description)).IsEquivalentTo(["on the server", "from the file"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(report.Overwritten.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("wrong", new[] { "status_description" }, "needs its name typed", false)]
    [Arguments("wrong", new[] { "status_description" }, "needs its name typed", true)]
    [Arguments("user_status_changes", new string[0], "needs the columns", false)]
    [Arguments("user_status_changes", new string[0], "needs the columns", true)]
    [Arguments("user_status_changes", new[] { "changed_at" }, "cannot be overwritten", false)]
    [Arguments("user_status_changes", new[] { "changed_at" }, "cannot be overwritten", true)]
    [Arguments("user_status_changes", new[] { "id; DROP TABLE users" }, "cannot be overwritten", false)]
    [Arguments("user_status_changes", new[] { "id; DROP TABLE users" }, "cannot be overwritten", true)]
    public async Task An_overwrite_that_is_not_confirmed_or_not_valid_is_refused_before_anything_changes(string confirm, string[] columns, string why, bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LegacyImporter.RunAsync(Import(app, fixture.Path, c => c["user_status_changes"] = new OverwriteChoice(columns, confirm))));

        await Assert.That(refused!.Message).Contains(why);
        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("on the server", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_table_that_takes_no_choice_yet_is_refused_not_ignored(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;

        var skip = await Assert.ThrowsAsync<InvalidOperationException>(async () => await LegacyImporter.RunAsync(Import(app, fixture.Path, null, "friendships")));
        var overwrite = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LegacyImporter.RunAsync(Import(app, fixture.Path, c => c["no_such_table"] = new OverwriteChoice(["message"], "no_such_table"))));

        await Assert.That(skip!.Message).Contains("cannot be skipped");
        await Assert.That(overwrite!.Message).Contains("cannot be overwritten");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_skipped_table_is_left_alone_while_the_others_are_imported(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;
        fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_feed_bio (created_at, user_id, display_name, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{Iso(Second(app.Time.GetUtcNow().AddDays(-3)).AddHours(1))}', '{Alice}', 'Alice', 'hello', '', '[]', '[]')");

        await LegacyImporter.RunAsync(Import(app, fixture.Path, null, "user_status_changes"));

        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("on the server", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Set<VRCX.Common.VrcxDb.UserBioChange>().CountAsync()).IsEqualTo(1);
    }

    private static Task<string?> TextAsync(VrcxScenario app, string sql) => LegacyScenario.TextAsync(app, sql);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_typed_columns_are_overwritten_from_the_compared_text_a_duration_a_list_and_a_time(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        // A move whose stay the file counts as an hour and the server as 59 minutes.
        fixture.Run($"INSERT INTO {prefix}_feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES ('{At(120)}', '{Bob}', 'Bob', '{There}', 'Bar', '{Here}', 3600000, '')");
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_location, previous_state, duration_at_previous) VALUES ('{Bob}', '{At(120)}', 'location'::presence_kind, '{There}', '{Here}', 'online'::user_state, '00:59:00')");
        // A bio whose links differ.
        fixture.Run($"INSERT INTO {prefix}_feed_bio (created_at, user_id, display_name, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{At(61)}', '{Alice}', 'Alice', 'hello', '', '[\"https://file.example\"]', '[]')");
        await Server(app, $"INSERT INTO user_bio_changes (user_id, changed_at, bio, previous_bio, bio_links, previous_bio_links) VALUES ('{Alice}', '{At(61)}', 'hello', '', ARRAY['https://server.example'], ARRAY[]::text[])");
        // Bob's visit: the file says he left at minute 64, the server at 90.
        fixture.Run($"INSERT INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES ('{At(60)}', '{Here}', 'wrld_club', 'Club', 3600000, '')");
        fixture.Run($"INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time) VALUES ('{At(62)}', 'OnPlayerJoined', 'Bob', '{Here}', '{Bob}', NULL)");
        fixture.Run($"INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time) VALUES ('{At(64)}', 'OnPlayerLeft', 'Bob', '{Here}', '{Bob}', NULL)");
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = "wrld_club", Name = "Club", FirstSeenAt = t0, UpdatedAt = t0 });
            db.Instances.Add(new VRCX.Common.VrcxDb.Instance { Location = Here, WorldId = "wrld_club", InstanceId = "777", InstanceName = "777", Type = VRCX.Common.VrcxDb.InstanceAccessType.Friends, FirstSeenAt = t0 });
            db.InstanceVisits.Add(new VRCX.Common.VrcxDb.InstanceVisit { UserId = Bob, InstanceLocation = Here, JoinedAt = t0.AddMinutes(62), LeftAt = t0.AddMinutes(90), Source = VRCX.Common.VrcxDb.VisitSource.GameLog });
            await db.SaveChangesAsync();
        }

        await LegacyImporter.RunAsync(Import(app, fixture.Path, c =>
        {
            c["presence_events"] = new OverwriteChoice(["duration"], "presence_events");
            c["user_bio_changes"] = new OverwriteChoice(["bio_links"], "user_bio_changes");
            c["stored_instance_visits (source game_log)"] = new OverwriteChoice(["left_at"], "stored_instance_visits (source game_log)");
        }));

        // Read as the server reads them, so a value written in a form the model cannot read back fails here.
        await using var stored = app.CreateDbContext();
        await Assert.That((await stored.PresenceEvents.SingleAsync(p => p.UserId == Bob)).DurationAtPrevious).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That((await stored.UserBioChanges.SingleAsync()).BioLinks).IsEquivalentTo(["https://file.example"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((await stored.InstanceVisits.SingleAsync(v => v.UserId == Bob && v.Source == VRCX.Common.VrcxDb.VisitSource.GameLog)).LeftAt).IsEqualTo(t0.AddMinutes(64));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Notifications_and_parser_rows_take_an_overwrite_and_a_skip_like_the_feeds(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        fixture.Run($"INSERT INTO {fixture.Prefixes[0]}_notifications (id, created_at, type, sender_user_id, message, expired) VALUES ('not_text', '{At(63)}', 'invite', '{Alice}', 'one', 0)");
        await Server(app, $"INSERT INTO notifications (id, owner_user_id, version, type, sender_user_id, message, seen, hidden, log_hidden, created_at, fetched_at) VALUES ('not_text', '{Me}', 1, 'invite', '{Alice}', 'two', true, false, false, '{At(63)}', '{At(63)}')");
        fixture.Run($"INSERT INTO gamelog_video_play (created_at, video_url, video_name, video_id, location, display_name, user_id) VALUES ('{At(62)}', 'https://example.invalid/b', 'Tune', NULL, '{Here}', 'Alice', '{Alice}')");
        await Server(app, $"INSERT INTO video_plays (at, user_id, display_name, video_url, video_name) VALUES ('{At(62)}', '{Alice}', 'Alice', 'https://example.invalid/b', 'Tune (live)')");
        fixture.Run($"INSERT INTO gamelog_resource_load (created_at, resource_url, resource_type, location) VALUES ('{At(64)}', 'https://example.invalid/new.png', 'ImageLoad', '{Here}')");
        fixture.Run($"INSERT INTO gamelog_event (created_at, data) VALUES ('{At(65)}', 'a line')");
        await Server(app, $"INSERT INTO resource_loads (at, url, kind) VALUES ('{At(900)}', 'https://example.invalid/late.png', 'image')");

        await LegacyImporter.RunAsync(Import(app, fixture.Path, c =>
        {
            c["notifications"] = new OverwriteChoice(["message"], "notifications");
            c["video_plays"] = new OverwriteChoice(["video_name"], "video_plays");
        }, "resource_loads"));

        await Assert.That(await TextAsync(app, "SELECT message FROM notifications WHERE id = 'not_text'")).IsEqualTo("one");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM notifications")).IsEqualTo("1");
        await Assert.That(await TextAsync(app, "SELECT video_name FROM video_plays")).IsEqualTo("Tune");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM video_plays")).IsEqualTo("1");
        // The skipped table is left alone and the one not skipped is imported.
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM resource_loads")).IsEqualTo("1");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM game_log_events")).IsEqualTo("1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_friend_log_takes_an_overwrite_and_a_skip_like_the_other_tables(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        app.Vrchat.Friend(Alice, "Alice");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new VRCX.Common.VrcxDb.User { Id = Bob, DisplayName = "Bob" });
            await db.SaveChangesAsync();
        }
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string Log(int minutes, string type, string user, string? name = null, string? trust = null, string? previousTrust = null, int? number = null) =>
            $"INSERT INTO {prefix}_friend_log_history (created_at, type, user_id, display_name, previous_display_name, trust_level, previous_trust_level, friend_number) VALUES ('{Iso(t0.AddMinutes(minutes))}', '{type}', '{user}', {(name is null ? "NULL" : $"'{name}'")}, NULL, {(trust is null ? "NULL" : $"'{trust}'")}, {(previousTrust is null ? "NULL" : $"'{previousTrust}'")}, {(number is null ? "NULL" : number.ToString())})";
        // The friendship's number: the file says 3, the server 5.
        fixture.Run(Log(70, "Friend", Alice, "Alice", number: 3));
        await Server(app, $"UPDATE friendships SET friend_number = 5, started_at = '{Iso(t0.AddMinutes(70))}' WHERE friend_user_id = '{Alice}'");
        // A trust change both saw, noted under two names.
        fixture.Run(Log(80, "TrustLevel", Alice, "Alice From File", "Known User", "User"));
        await Server(app, $"INSERT INTO user_trust_changes (user_id, changed_at, previous_trust_level, trust_level, display_name) VALUES ('{Alice}', '{Iso(t0.AddMinutes(80))}', 'User', 'Known User', 'Alice From Server')");
        // A request only the file holds, which is left out.
        fixture.Run($"INSERT INTO {prefix}_friend_log_history (created_at, type, user_id, display_name) VALUES ('{Iso(t0.AddMinutes(90))}', 'FriendRequest', '{Bob}', 'Bob')");

        await LegacyImporter.RunAsync(Import(app, fixture.Path, c =>
        {
            c["friendships (started_at)"] = new OverwriteChoice(["friend_number"], "friendships (started_at)");
            c["user_trust_changes"] = new OverwriteChoice(["display_name"], "user_trust_changes");
        }, "friend_request_events"));

        await Assert.That(await TextAsync(app, $"SELECT friend_number::text FROM friendships WHERE friend_user_id = '{Alice}'")).IsEqualTo("3");
        await Assert.That(await TextAsync(app, "SELECT display_name FROM user_trust_changes")).IsEqualTo("Alice From File");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM user_trust_changes")).IsEqualTo("1");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM friend_request_events")).IsEqualTo("0");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Snapshot_comparison_uses_import_identity_and_never_discloses_setting_values(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        var at = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(at, Me, Other);
        var first = fixture.Prefixes[0];
        var second = fixture.Prefixes[1];
        fixture.Run($"INSERT INTO {first}_avatar_history VALUES ('avtr_test', '{Iso(at)}', 2000)");
        fixture.Run($"INSERT INTO {first}_mutual_graph_meta VALUES ('{Alice}', '{Iso(at)}', 0)");
        fixture.Run($"INSERT INTO {first}_mutual_graph_links VALUES ('{Alice}', '{Bob}')");
        fixture.Run($"INSERT INTO {first}_user_profile VALUES ('{Alice}', 'recent', '[]', '{Iso(at)}')");
        fixture.Run($"INSERT INTO {second}_user_profile VALUES ('{Alice}', 'old', '[]', '{Iso(at.AddDays(-1))}')");
        fixture.Run("INSERT INTO avatar_tags VALUES ('avtr_test', 'blue', 'cyan')");
        fixture.Run("INSERT INTO configs VALUES ('config:test', 'original-private'), ('config:savedcredentials', 'hidden-private')");
        await LegacyImporter.RunAsync(Import(app, fixture.Path));

        fixture.Run($"INSERT INTO {second}_avatar_history VALUES ('avtr_test', '{Iso(at)}', 3000)");
        fixture.Run($"UPDATE {first}_avatar_history SET time = 4000");
        fixture.Run($"UPDATE {first}_mutual_graph_meta SET opted_out = 1");
        fixture.Run($"INSERT INTO {second}_mutual_graph_links VALUES ('{Alice}', '{Bob}')");
        fixture.Run("UPDATE avatar_tags SET color = 'green'");
        fixture.Run("UPDATE configs SET value = 'changed-private' WHERE key = 'config:test'");
        var report = await CompareAsync(app, fixture.Path);
        TableComparison Table(string target) => report.Comparisons.Single(c => c.Target == target);
        var wear = Table("avatar_usages");
        await Assert.That((wear.Differs, wear.OnlyInFile, wear.Columns.Keys.Single())).IsEqualTo((1L, 1L, "time_spent"));
        var links = Table("mutual_friend_links");
        await Assert.That((links.Matched, links.OnlyInFile)).IsEqualTo((1L, 1L));
        await Assert.That(Table("mutual_graph_meta").Columns.Keys.Single()).IsEqualTo("opted_out");
        await Assert.That(Table("avatar_tags").Columns.Keys.Single()).IsEqualTo("color");
        var profiles = Table("users (profile)");
        await Assert.That((profiles.Matched, profiles.Folded)).IsEqualTo((1L, 1L));
        var settings = Table("legacy_settings");
        await Assert.That((settings.Differs, settings.Choosable)).IsEqualTo((1L, false));
        var json = ComparisonReport.ToJson(report);
        await Assert.That(json).DoesNotContain("-private");
        await Assert.That(json).DoesNotContain("savedcredentials");
        var markdown = ComparisonReport.ToMarkdown(report);
        await Assert.That(markdown).DoesNotContain("-private");
        await Assert.That(markdown).DoesNotContain("1970-01-01");
        await Assert.That(markdown).DoesNotContain("\u001f");
        await Assert.That((await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target == "avatar_usages").Differs).IsEqualTo(1L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Memos_notes_moderations_favorites_and_caches_are_compared_by_what_they_are_about_not_by_time(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        // Memos: one both hold alike, one that differs, one only each side holds. Their times are years apart: no window.
        fixture.Run($"INSERT INTO memos (user_id, edited_at, memo) VALUES ('{Alice}', '{At(5)}', 'same'), ('{Bob}', '{At(6)}', 'file version'), ('{Carol}', '{At(7)}', 'only file')");
        await Server(app, $"INSERT INTO user_memos (user_id, memo, updated_at) VALUES ('{Alice}', 'same', '{Iso(t0.AddYears(-2))}'), ('{Bob}', 'server version', '{Iso(t0.AddYears(-2))}')");
        // Notes and moderations.
        fixture.Run($"INSERT INTO {prefix}_notes (user_id, display_name, note, created_at) VALUES ('{Alice}', 'Alice', 'a note', '{At(5)}')");
        await Server(app, $"INSERT INTO user_notes (id, owner_user_id, target_user_id, note, created_at, fetched_at) VALUES ('not_1', '{Me}', '{Alice}', 'another note', now(), now())");
        fixture.Run($"INSERT INTO {prefix}_moderation (user_id, updated_at, display_name, block, mute) VALUES ('{Bob}', '{At(5)}', 'Bob', 1, 0), ('{Carol}', '{At(5)}', 'Carol', 0, 1)");
        await Server(app, $"INSERT INTO moderations_against (owner_user_id, user_id, display_name, block, mute, updated_at) VALUES ('{Me}', '{Bob}', 'Bob', false, false, now())");
        // Favorites, groups and prints: one both hold, one only the file holds.
        fixture.Run($"INSERT INTO favorite_friend (user_id, group_name, created_at) VALUES ('{Alice}', 'Close', '{At(5)}'), ('{Bob}', 'Close', '{At(5)}')");
        fixture.Run($"INSERT INTO favorite_print (print_id, created_at) VALUES ('prnt_1', '{At(5)}')");
        await Server(app, $"INSERT INTO local_favorites (owner_user_id, type, group_name, target_id, created_at) VALUES ('{Me}', 'friend'::favorite_type, 'Close', '{Alice}', now())");
        await Server(app, $"INSERT INTO local_favorite_groups (owner_user_id, type, name, created_at) VALUES ('{Me}', 'friend'::favorite_type, 'Close', now())");
        // A cached avatar both hold, named differently.
        fixture.Run("INSERT INTO cache_avatar (id, added_at, author_id, author_name, name, release_status, description) VALUES ('avtr_1', '2026-01-01T00:00:00Z', 'usr_alice', 'Alice', 'File name', 'public', 'd')");
        await Server(app, "INSERT INTO avatars (id, name, description, author_id, author_name, image_url, thumbnail_image_url, release_status, tags, version, featured, platforms, created_at, updated_at, is_stub, first_seen_at, fetched_at) VALUES ('avtr_1', 'Server name', 'd', 'usr_alice', 'Alice', '', '', 'public', ARRAY[]::text[], 1, false, ARRAY[]::text[], now(), now(), false, now(), now())");

        var report = await CompareAsync(app, fixture.Path);

        var memos = report.Comparisons.Single(c => c.Target == "user_memos");
        await Assert.That((memos.Matched, memos.Differs, memos.OnlyInFile, memos.OnlyOnServer)).IsEqualTo((1L, 1L, 1L, 0L));
        await Assert.That(memos.WindowFrom).IsNull();
        await Assert.That(memos.Windowless).IsTrue();
        var notes = report.Comparisons.Single(c => c.Target == "user_notes");
        await Assert.That((notes.Differs, notes.Columns.Keys.Single())).IsEqualTo((1L, "note"));
        var moderations = report.Comparisons.Single(c => c.Target == "moderations_against");
        await Assert.That((moderations.Differs, moderations.OnlyInFile)).IsEqualTo((1L, 1L));
        var favorites = report.Comparisons.Single(c => c.Target == "local_favorites");
        await Assert.That((favorites.Matched, favorites.OnlyInFile)).IsEqualTo((1L, 1L));
        await Assert.That(report.Comparisons.Single(c => c.Target == "local_favorite_groups").Matched).IsEqualTo(1L);
        // Empty state on the server means the print really is missing, regardless of uptime.
        var prints = report.Comparisons.Single(c => c.Target == "print_favorites");
        await Assert.That((prints.FileRows, prints.ServerRows)).IsEqualTo((1L, 0L));
        await Assert.That(prints.OnlyInFile).IsEqualTo(1L);
        var avatars = report.Comparisons.Single(c => c.Target == "avatars");
        await Assert.That((avatars.Differs, avatars.Columns.Keys.Single())).IsEqualTo((1L, "name"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_memo_or_note_or_moderation_can_be_overwritten_and_the_caches_and_favorites_only_skipped(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        fixture.Run($"INSERT INTO memos (user_id, edited_at, memo) VALUES ('{Bob}', '{At(6)}', 'file version')");
        await Server(app, $"INSERT INTO user_memos (user_id, memo, updated_at) VALUES ('{Bob}', 'server version', '{Iso(t0.AddYears(-2))}')");
        fixture.Run($"INSERT INTO {prefix}_notes (user_id, display_name, note, created_at) VALUES ('{Alice}', 'Alice', 'a note', '{At(5)}')");
        await Server(app, $"INSERT INTO user_notes (id, owner_user_id, target_user_id, note, created_at, fetched_at) VALUES ('not_1', '{Me}', '{Alice}', 'another note', now(), now())");
        fixture.Run($"INSERT INTO {prefix}_moderation (user_id, updated_at, display_name, block, mute) VALUES ('{Bob}', '{At(5)}', 'Bob', 1, 0)");
        await Server(app, $"INSERT INTO moderations_against (owner_user_id, user_id, display_name, block, mute, updated_at) VALUES ('{Me}', '{Bob}', 'Bob', false, false, now())");
        fixture.Run($"INSERT INTO favorite_friend (user_id, group_name, created_at) VALUES ('{Alice}', 'Close', '{At(5)}')");
        fixture.Run("INSERT INTO cache_avatar (id, added_at, author_id, author_name, name, release_status) VALUES ('avtr_9', '2026-01-01T00:00:00Z', 'usr_alice', 'Alice', 'Cached', 'public')");

        await LegacyImporter.RunAsync(Import(app, fixture.Path, c =>
        {
            c["user_memos"] = new OverwriteChoice(["memo"], "user_memos");
            c["user_notes"] = new OverwriteChoice(["note"], "user_notes");
            c["moderations_against"] = new OverwriteChoice(["block"], "moderations_against");
        }, "local_favorites", "avatars"));

        await Assert.That(await TextAsync(app, $"SELECT memo FROM user_memos WHERE user_id = '{Bob}'")).IsEqualTo("file version");
        await Assert.That(await TextAsync(app, "SELECT note FROM user_notes WHERE id = 'not_1'")).IsEqualTo("a note");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM user_notes")).IsEqualTo("1");
        await using (var db = app.CreateDbContext())
            await Assert.That((await db.ModerationsAgainst.SingleAsync(m => m.UserId == Bob)).Block).IsTrue();
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM local_favorites")).IsEqualTo("0");
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM avatars WHERE id = 'avtr_9'")).IsEqualTo("0");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LegacyImporter.RunAsync(Import(app, fixture.Path, c => c["avatars"] = new OverwriteChoice(["name"], "avatars"))));
        await Assert.That(refused!.Message).Contains("cannot be overwritten");
    }

    // ---- through the endpoints, as the Settings page does ----------------------------------

    private static async Task<string> UploadAsync(VrcxScenario app, string path)
    {
        byte[] file;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[stream.Length];
            await stream.ReadExactlyAsync(file);
        }
        var start = await app.Api.PostAsJsonAsync("/1/legacy-import", new { size = file.LongLength });
        await VrcxScenario.EnsureSuccessAsync(start, "start upload");
        var uploadId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploadId").GetString()!;
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsync($"/1/legacy-import/{uploadId}?offset=0", content), "upload");
        return uploadId;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_comparison_is_started_read_and_downloaded_through_the_endpoints(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;
        await Assert.That((await app.Api.GetAsync("/1/legacy-import/comparison")).StatusCode).IsEqualTo(System.Net.HttpStatusCode.NotFound);
        var uploadId = await UploadAsync(app, fixture.Path);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync($"/1/legacy-import/{uploadId}/compare", null), "compare");
        await app.Services.GetRequiredService<LegacyImportRuns>().Running;

        await Assert.That((await app.GetJsonAsync("/1/legacy-import")).GetProperty("state").GetString()).IsEqualTo("checked");
        var json = await app.GetJsonAsync("/1/legacy-import/comparison");
        var status = json.GetProperty("comparisons").EnumerateArray().Single(c => c.GetProperty("target").GetString() == "user_status_changes");
        await Assert.That(status.GetProperty("fileRows").GetInt64()).IsEqualTo(1);
        var markdown = await app.Api.GetAsync("/1/legacy-import/comparison.md");
        await Assert.That(markdown.Content.Headers.ContentType!.MediaType).IsEqualTo("text/markdown");
        await Assert.That(await markdown.Content.ReadAsStringAsync()).Contains("`user_status_changes`");
        // Nothing was written.
        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("on the server", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_import_with_an_unconfirmed_overwrite_is_refused_before_it_starts(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;
        var uploadId = await UploadAsync(app, fixture.Path);

        var response = await app.Api.PostAsJsonAsync($"/1/legacy-import/{uploadId}/import",
            new { overwrite = new Dictionary<string, object> { ["user_status_changes"] = new { columns = new[] { "status_description" }, confirm = "yes" } } });

        await Assert.That((int)response.StatusCode).IsEqualTo(400);
        await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).Contains("LegacyImport.InvalidChoice");
        await Assert.That((await app.GetJsonAsync("/1/legacy-import")).GetProperty("state").GetString()).IsEqualTo("uploaded");
        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("on the server", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_import_with_a_confirmed_overwrite_changes_the_chosen_column(bool local)
    {
        var (app, fixture) = await OneDifferingStatusAsync(local);
        await using var _ = app;
        using var __ = fixture;
        var uploadId = await UploadAsync(app, fixture.Path);

        var response = await app.Api.PostAsJsonAsync($"/1/legacy-import/{uploadId}/import",
            new { overwrite = new Dictionary<string, object> { ["user_status_changes"] = new { columns = new[] { "status_description" }, confirm = "user_status_changes" } } });
        await VrcxScenario.EnsureSuccessAsync(response, "import");
        await app.Services.GetRequiredService<LegacyImportRuns>().Running;

        await Assert.That(await StatusRowsAsync(app)).IsEquivalentTo([("from the file", (string?)"server before")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_row_only_in_the_file_is_told_apart_by_whether_the_server_was_running(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string File(int minutes, string user, string description) =>
            $"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES ('{Iso(t0.AddMinutes(minutes))}', '{user}', 'x', 'busy', '{description}', 'active', '')";
        // Both apps saw Alice at the start and the end, which fixes the window.
        foreach (var minutes in new[] { 60, 600 })
        {
            fixture.Run(File(minutes, Alice, "same"));
            await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description) VALUES ('{Alice}', '{Iso(t0.AddMinutes(minutes))}', 'busy', 'same', 'active', '')");
        }
        // The server ran from 1 h 30 to 3 h and from 5 h to 11 h. Bob's changes the file alone has: one before the server wrote down
        // when it ran, two while it was up, one while it was off.
        await Server(app, $"INSERT INTO server_runs (started_at, last_heartbeat_at, stopped_at) VALUES ('{Iso(t0.AddMinutes(90))}', '{Iso(t0.AddHours(3))}', '{Iso(t0.AddHours(3))}'), ('{Iso(t0.AddHours(5))}', '{Iso(t0.AddHours(11))}', '{Iso(t0.AddHours(11))}')");
        foreach (var (minutes, description) in new[] { (75, "before records"), (120, "up"), (240, "down"), (360, "up again") }) fixture.Run(File(minutes, Bob, description));

        // A quiet hour, a server outage and a change near a VRCX observation.
        foreach (var minutes in new[] { 150, 240, 361 })
            await Server(app, $"INSERT INTO user_status_changes (user_id, changed_at, status, previous_status) VALUES ('{Carol}', '{Iso(t0.AddMinutes(minutes))}', 'busy', 'active')");
        // A PC owner's own state is not in the friend feed unless another account follows them.
        await app.LoginAsync();
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_state) VALUES ('{app.AccountId}', '{Iso(t0.AddMinutes(360))}', 'offline'::presence_kind, 'offline', 'online'::user_state)");
        // Only the friend's transition out of the game belongs in the feed.
        foreach (var (from, to) in new[] { ("private", "traveling:traveling"), ("offline:offline", "private") })
            await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_location, previous_state) VALUES ('{Carol}', '{Iso(t0.AddMinutes(361))}', 'location'::presence_kind, '{to}', '{from}', 'online'::user_state)");
        await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_location, previous_state) VALUES ('{Carol}', '{Iso(t0.AddMinutes(361))}', 'location'::presence_kind, 'private', 'private', 'online'::user_state)");
        foreach (var (kind, previous) in new[] { ("online", "online"), ("offline", "active"), ("active", "online") })
            await Server(app, $"INSERT INTO presence_events (user_id, at, kind, location, previous_state) VALUES ('{Carol}', '{Iso(t0.AddMinutes(360))}', '{kind}'::presence_kind, 'offline', '{previous}'::user_state)");

        var report = await CompareAsync(app, fixture.Path);
        var live = report.LiveComparisons.Single(c => c.Target == "user_status_changes");
        await Assert.That(live.OnlyInFile).IsEqualTo(2);
        await Assert.That(live.OnlyInFileWhileUp).IsEqualTo(2);
        await Assert.That(live.SampleOnlyOnServer.Single().At).IsEqualTo(t0.AddMinutes(361));
        var presence = report.LiveComparisons.Single(c => c.Target == "presence_events");
        await Assert.That(presence.OnlyOnServer).IsEqualTo(1);
        await Assert.That(presence.PresenceByKind["offline"].OnlyOnServer).IsEqualTo(1);
        await Assert.That(ComparisonReport.ToMarkdown(report)).Contains("| offline | 0 | 0 | 0 | 1 |");
        using var json = JsonDocument.Parse(ComparisonReport.ToJson(report));
        await Assert.That(json.RootElement.GetProperty("liveComparisons").GetArrayLength()).IsEqualTo(5);

        var status = report.Comparisons.Single(c => c.Target == "user_status_changes");
        await Assert.That(status.OnlyInFile).IsEqualTo(4);
        await Assert.That(status.OnlyInFileBeforeRecords).IsEqualTo(1);
        await Assert.That(status.OnlyInFileWhileUp).IsEqualTo(2);
        await Assert.That(status.OnlyInFileWhileDown).IsEqualTo(1);
        var small = await LegacyImporter.RunAsync(LegacyScenario.Options(app, fixture.Path) with { Compare = true, CompareSamples = 2 });
        var samples = small.Comparisons.Single(c => c.Target == "user_status_changes").SampleOnlyInFile;
        await Assert.That(samples.Select(r => r.ServerWas)).IsEquivalentTo(new Uptime?[] { Uptime.Up, Uptime.Up });
        await Assert.That(status.SampleOnlyInFile.Single(r => r.File["status_description"] == "down").ServerWas).IsEqualTo(Uptime.Down);
        await Assert.That(ComparisonReport.ToMarkdown(new ImportReport { Comparisons = { status } })).Contains("1 fell while the server was not running, 2 while it was");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unknown_friend_numbers_cannot_overwrite_real_ones_and_only_unpaired_initial_starts_are_ignored(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        app.Vrchat.Friend(Alice, "Alice");
        app.Vrchat.Friend(Bob, "Bob");
        app.Vrchat.Friend(Carol, "Carol");
        app.Vrchat.Friend("usr_dave", "Dave");
        app.Vrchat.Friend("usr_eve", "Eve");
        await app.LoginAsync();
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        fixture.Run($"""
            INSERT INTO {prefix}_friend_log_history (created_at, type, user_id, display_name, friend_number) VALUES
            ('{Iso(t0)}', 'Friend', '{Alice}', 'Alice', 0),
            ('{Iso(t0.AddHours(5))}', 'Friend', 'usr_eve', 'Eve', 5)
            """);
        await Server(app, $"""
            UPDATE friendships SET started_at = CASE
                WHEN friend_user_id IN ('{Alice}', '{Bob}') THEN '{Iso(t0)}'::timestamptz
                WHEN friend_user_id = 'usr_eve' THEN '{Iso(t0.AddHours(5))}'::timestamptz
                ELSE '{Iso(t0.AddHours(1))}'::timestamptz END
            """);
        var number = $"SELECT friend_number::text FROM friendships WHERE friend_user_id = '{Alice}'";
        var original = await TextAsync(app, number);
        await Assert.That(int.Parse(original!, CultureInfo.InvariantCulture)).IsGreaterThan(0);

        const string target = "friendships (started_at)";
        var report = await CompareAsync(app, fixture.Path);
        var starts = report.Comparisons.Single(c => c.Target == target);
        await Assert.That(starts.Matched).IsEqualTo(1);
        await Assert.That(starts.Differs).IsEqualTo(0);
        await Assert.That(starts.OnlyOnServer).IsEqualTo(2);
        await Assert.That(starts.SampleOnlyOnServer.Select(r => r.UserId)).IsEquivalentTo([Carol, "usr_dave"], TUnit.Assertions.Enums.CollectionOrdering.Any);

        var imported = await LegacyImporter.RunAsync(Import(app, fixture.Path, c => c[target] = new OverwriteChoice(["friend_number"], target)));
        await Assert.That(imported.Overwritten.Count).IsEqualTo(0);
        await Assert.That(await TextAsync(app, number)).IsEqualTo(original);
    }

    [Test]
    [Arguments(1450, true)]
    [Arguments(2000, true)]
    [Arguments(2001, false)]
    [Arguments(-2000, true)]
    [Arguments(-2001, false)]
    public async Task Friendship_starts_pair_within_two_seconds_and_ends_still_within_one(int milliseconds, bool paired)
    {
        await using var app = await LegacyScenario.StartAsync(false);
        app.Vrchat.SetMe(Me, "Me");
        app.Vrchat.Friend(Alice, "Alice");
        await app.LoginAsync();
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var file = t0.AddHours(1).AddMilliseconds(milliseconds);
        var end = t0.AddHours(2).AddMilliseconds(1450);
        fixture.Run($"""
            INSERT INTO {fixture.Prefixes[0]}_friend_log_history (created_at, type, user_id, display_name, friend_number) VALUES
            ('{Iso(file)}', 'Friend', '{Alice}', 'Alice', 7),
            ('{Iso(end)}', 'Unfriend', '{Alice}', 'Alice', 7)
            """);
        await Server(app, $"UPDATE friendships SET friend_number = 7, started_at = '{Iso(t0.AddHours(1))}', ended_at = '{Iso(t0.AddHours(2))}' WHERE friend_user_id = '{Alice}'");

        // Include both events even though the default comparison excludes the last ten minutes.
        var report = await LegacyImporter.RunAsync(LegacyScenario.Options(app, fixture.Path) with
        {
            Compare = true, CompareFrom = t0, CompareTo = t0.AddHours(3)
        });

        var starts = report.Comparisons.Single(c => c.Target == "friendships (started_at)");
        await Assert.That(starts.Matched).IsEqualTo(paired ? 1 : 0);
        await Assert.That(starts.OnlyInFile).IsEqualTo(paired ? 0 : 1);
        await Assert.That(starts.OnlyOnServer).IsEqualTo(paired ? 0 : 1);
        var ends = report.Comparisons.Single(c => c.Target == "friendships (ended_at)");
        await Assert.That(ends.Matched).IsEqualTo(0);
        await Assert.That(ends.OnlyInFile).IsEqualTo(1);
        await Assert.That(ends.OnlyOnServer).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_friend_log_is_compared_by_transition_and_by_exact_time_not_by_a_window(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        app.Vrchat.Friend(Alice, "Alice");
        app.Vrchat.Friend(Bob, "Bob");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new VRCX.Common.VrcxDb.User { Id = Carol, DisplayName = "Carol" });
            await db.SaveChangesAsync();
        }
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string Log(int minutes, string type, string user, string? name = null, string? previousName = null, string? trust = null, string? previousTrust = null, int? number = null) =>
            $"INSERT INTO {prefix}_friend_log_history (created_at, type, user_id, display_name, previous_display_name, trust_level, previous_trust_level, friend_number) VALUES ('{Iso(t0.AddMinutes(minutes))}', '{type}', '{user}', {Sql(name)}, {Sql(previousName)}, {Sql(trust)}, {Sql(previousTrust)}, {(number is null ? "NULL" : number.ToString())})";
        static string Sql(string? value) => value is null ? "NULL" : $"'{value}'";
        // A rename both apps saw, noticed half an hour apart; one only the file saw.
        fixture.Run(Log(150, "DisplayName", Alice, "Alice B", "Alice A"));
        await Server(app, $"INSERT INTO user_display_name_changes (user_id, changed_at, previous_display_name, display_name) VALUES ('{Alice}', '{Iso(t0.AddMinutes(120))}', 'Alice A', 'Alice B')");
        fixture.Run(Log(200, "DisplayName", Bob, "Bob B", "Bob A"));
        // A friendship both saw begin at the same second, and one the server dates later.
        fixture.Run(Log(70, "Friend", Alice, "Alice B", number: 3));
        await Server(app, $"UPDATE friendships SET friend_number = 5, started_at = '{Iso(t0.AddMinutes(70))}' WHERE friend_user_id = '{Alice}'");
        fixture.Run(Log(80, "Friend", Bob, "Bob B", number: 4));
        await Server(app, $"UPDATE friendships SET friend_number = 4, started_at = '{Iso(t0.AddMinutes(95))}' WHERE friend_user_id = '{Bob}'");
        // Window ends: both sides hold a late row of each kind.
        fixture.Run(Log(500, "Friend", Carol, "Carol B", number: 6));
        await Server(app, $"INSERT INTO friendships (owner_user_id, friend_user_id, friend_number, started_at, last_confirmed_at) VALUES ('{Me}', '{Carol}', 6, '{Iso(t0.AddMinutes(500))}', now())");
        fixture.Run(Log(900, "DisplayName", Carol, "Carol B", "Carol A"));
        await Server(app, $"INSERT INTO user_display_name_changes (user_id, changed_at, previous_display_name, display_name) VALUES ('{Carol}', '{Iso(t0.AddMinutes(901))}', 'Carol A', 'Carol B')");

        var report = await CompareAsync(app, fixture.Path);

        var names = report.Comparisons.Single(c => c.Target == "user_display_name_changes");
        await Assert.That(names.Matched).IsEqualTo(1);
        await Assert.That(names.OnlyInFile).IsEqualTo(1);
        await Assert.That(names.SampleOnlyInFile.Single().UserId).IsEqualTo(Bob);
        var started = report.Comparisons.Single(c => c.Target == "friendships (started_at)");
        await Assert.That(started.Differs).IsEqualTo(1);
        await Assert.That(started.Columns.Keys).IsEquivalentTo(["friend_number"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        // Bob's friendship starts 15 minutes apart: not the same moment, so it is one on each side.
        await Assert.That(started.OnlyInFile).IsEqualTo(1);
        await Assert.That(started.OnlyOnServer).IsEqualTo(1);
        await Assert.That(started.Choosable).IsTrue();
        await Assert.That(report.Comparisons.Single(c => c.Target == "user_status_changes").Choosable).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Delayed_account_stays_pair_by_both_endpoints_without_combining_returns_or_other_players(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var start = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(start, Me);
        foreach (var minute in new[] { 0, 10, 20, 30, 40, 50, 100 })
        {
            var at = Iso(start.AddMinutes(minute));
            fixture.Run($"INSERT INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES ('{at}', '{Here}', 'wrld_club', 'Club', 120000, '')");
            fixture.Run($"INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time) VALUES ('{at}', 'OnPlayerJoined', 'Me', '{Here}', '{Me}', NULL)");
        }
        fixture.Run($"INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time) VALUES ('{Iso(start.AddMinutes(1))}', 'OnPlayerJoined', 'Bob', '{Here}', '{Bob}', NULL), ('{Iso(start.AddMinutes(2))}', 'OnPlayerLeft', 'Bob', '{Here}', '{Bob}', NULL)");
        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        // Use the imported fixture as the server's starting point, then shift
        // the joins, leaving one stay with a very different end and one open.
        await Server(app, $"""
            UPDATE stored_instance_visits SET joined_at = joined_at + interval '8 seconds',
                left_at = CASE WHEN joined_at = '{Iso(start.AddMinutes(20))}' THEN left_at - interval '40 seconds'
                               WHEN joined_at = '{Iso(start.AddMinutes(30))}' THEN NULL
                               ELSE left_at - interval '1 second' END
            WHERE joined_at > '{Iso(start)}' AND joined_at < '{Iso(start.AddMinutes(100))}';
            UPDATE stored_instance_visits SET joined_at = joined_at + interval '30 seconds'
                WHERE joined_at = '{Iso(start.AddMinutes(40).AddSeconds(8))}';
            INSERT INTO stored_instance_visits (user_id, instance_location, joined_at, left_at, source)
                SELECT user_id, instance_location, joined_at + interval '5 seconds', left_at, source
                FROM stored_instance_visits WHERE joined_at = '{Iso(start.AddMinutes(50).AddSeconds(8))}';
            """);
        var table = (await CompareAsync(app, fixture.Path)).Comparisons.Single(c => c.Target.StartsWith("stored_instance_visits", StringComparison.Ordinal));
        await Assert.That(table.OnlyInFile).IsEqualTo(5);
        await Assert.That(table.Notes.Any(n => n.StartsWith("1 completed", StringComparison.Ordinal))).IsTrue();
        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        await LegacyImporter.RunAsync(Import(app, fixture.Path));
        await Assert.That(await TextAsync(app, "SELECT count(*)::text FROM stored_instance_visits")).IsEqualTo("14");
        await Assert.That(await TextAsync(app, $"SELECT count(*)::text FROM stored_instance_visits WHERE joined_at = '{Iso(start.AddMinutes(10).AddSeconds(8))}'")).IsEqualTo("1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_game_log_is_compared_by_user_instance_and_join_time_and_the_leave_time_may_differ(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        var instance = VRCX.Vrchat.VrchatLocation.Parse(Here).InstanceLocation;
        using var fixture = Fixture.Create(t0, Me);
        void Join(int minutes, string type, string name, string? user) =>
            fixture.Run($"INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time) VALUES ('{Iso(t0.AddMinutes(minutes))}', '{type}', '{name}', '{Here}', {(user is null ? "NULL" : $"'{user}'")}, NULL)");
        // The PC's stay, and the account's own join line that gives the stay its owner.
        fixture.Run($"INSERT INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES ('{Iso(t0.AddMinutes(60))}', '{Here}', 'wrld_club', 'Club', 3600000, '')");
        Join(60, "OnPlayerJoined", "Me", Me);
        // Alice is there the same minutes on both sides; Bob left at 64 by the file and at 90 by the server;
        // Carol only the server saw; Dave is named only by his display name.
        Join(61, "OnPlayerJoined", "Alice", Alice); Join(66, "OnPlayerLeft", "Alice", Alice);
        Join(62, "OnPlayerJoined", "Bob", Bob); Join(64, "OnPlayerLeft", "Bob", Bob);
        Join(63, "OnPlayerJoined", "Dave", null); Join(65, "OnPlayerLeft", "Dave", null);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = "wrld_club", Name = "Club", FirstSeenAt = t0, UpdatedAt = t0 });
            db.Instances.Add(new VRCX.Common.VrcxDb.Instance { Location = instance, WorldId = "wrld_club", InstanceId = "777", InstanceName = "777", Type = VRCX.Common.VrcxDb.InstanceAccessType.Friends, FirstSeenAt = t0 });
            VRCX.Common.VrcxDb.InstanceVisit Visit(string user, int joined, int left) => new() { UserId = user, InstanceLocation = instance, JoinedAt = t0.AddMinutes(joined), LeftAt = t0.AddMinutes(left), Source = VRCX.Common.VrcxDb.VisitSource.GameLog };
            db.InstanceVisits.AddRange(Visit(Me, 60, 120), Visit(Alice, 61, 66), Visit(Bob, 62, 90), Visit(Carol, 63, 70));
            db.UnidentifiedVisits.Add(new VRCX.Common.VrcxDb.UnidentifiedVisit { DisplayName = "Dave", InstanceLocation = instance, JoinedAt = t0.AddMinutes(63), LeftAt = t0.AddMinutes(65) });
            // Both sides hold a late row, so the window reaches these.
            db.InstanceVisits.Add(Visit(Alice, 700, 710));
            db.UnidentifiedVisits.Add(new VRCX.Common.VrcxDb.UnidentifiedVisit { DisplayName = "Eve", InstanceLocation = instance, JoinedAt = t0.AddMinutes(800), LeftAt = t0.AddMinutes(801) });
            await db.SaveChangesAsync();
        }
        Join(700, "OnPlayerJoined", "Alice", Alice); Join(710, "OnPlayerLeft", "Alice", Alice);
        Join(800, "OnPlayerJoined", "Eve", null); Join(801, "OnPlayerLeft", "Eve", null);

        var report = await CompareAsync(app, fixture.Path);

        var visits = report.Comparisons.Single(c => c.Target == "stored_instance_visits (source game_log)");
        await Assert.That(visits.Matched).IsEqualTo(2);
        await Assert.That(visits.Differs).IsEqualTo(1);
        await Assert.That(visits.Columns.Keys).IsEquivalentTo(["left_at"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(visits.OnlyOnServer).IsEqualTo(1);
        await Assert.That(visits.OnlyInFile).IsEqualTo(0);
        await Assert.That(visits.Choosable).IsTrue();
        var named = report.Comparisons.Single(c => c.Target == "unidentified_visits");
        await Assert.That(named.Matched).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Video_plays_resource_loads_and_log_lines_are_compared_one_to_one_by_time_and_what_they_name(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        void Video(int minutes, string url, string name) =>
            fixture.Run($"INSERT INTO gamelog_video_play (created_at, video_url, video_name, video_id, location, display_name, user_id) VALUES ('{At(minutes)}', '{url}', '{name}', NULL, '{Here}', 'Alice', '{Alice}')");
        async Task ServerVideo(int minutes, string url, string name) =>
            await Server(app, $"INSERT INTO video_plays (at, user_id, display_name, video_url, video_name) VALUES ('{At(minutes)}', '{Alice}', 'Alice', '{url}', '{name}')");
        // One both saw alike, one both saw but named differently, one only each side has, and a late one on both.
        Video(61, "https://example.invalid/a", "Song"); await ServerVideo(61, "https://example.invalid/a", "Song");
        Video(62, "https://example.invalid/b", "Tune"); await ServerVideo(62, "https://example.invalid/b", "Tune (live)");
        Video(63, "https://example.invalid/c", "Only here");
        await ServerVideo(64, "https://example.invalid/d", "Only there");
        Video(700, "https://example.invalid/z", "Late"); await ServerVideo(700, "https://example.invalid/z", "Late");
        // Log lines: the same event, and one the server did not store; a resource load that matches.
        fixture.Run($"INSERT INTO gamelog_event (created_at, data) VALUES ('{At(61)}', 'line one')");
        fixture.Run($"INSERT INTO gamelog_event (created_at, data) VALUES ('{At(62)}', 'line two')");
        fixture.Run($"INSERT INTO gamelog_event (created_at, data) VALUES ('{At(700)}', 'late line')");
        await Server(app, $"INSERT INTO game_log_events (at, kind, data) VALUES ('{At(61)}', 'Event', 'line one'), ('{At(700)}', 'Event', 'late line')");
        fixture.Run($"INSERT INTO gamelog_resource_load (created_at, resource_url, resource_type, location) VALUES ('{At(61)}', 'https://example.invalid/i.png', 'ImageLoad', '{Here}')");
        fixture.Run($"INSERT INTO gamelog_resource_load (created_at, resource_url, resource_type, location) VALUES ('{At(700)}', 'https://example.invalid/j.png', 'ImageLoad', '{Here}')");
        await Server(app, $"INSERT INTO resource_loads (at, url, kind) VALUES ('{At(61)}', 'https://example.invalid/i.png', 'image'), ('{At(700)}', 'https://example.invalid/j.png', 'image')");

        var report = await CompareAsync(app, fixture.Path);

        var video = report.Comparisons.Single(c => c.Target == "video_plays");
        await Assert.That((video.Matched, video.Differs, video.OnlyInFile, video.OnlyOnServer)).IsEqualTo((1L, 1L, 1L, 1L));
        await Assert.That(video.Columns.Keys).IsEquivalentTo(["video_name"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(video.Choosable).IsTrue();
        var events = report.Comparisons.Single(c => c.Target == "game_log_events");
        await Assert.That((events.Matched, events.OnlyInFile, events.OnlyOnServer)).IsEqualTo((1L, 1L, 0L));
        var resources = report.Comparisons.Single(c => c.Target == "resource_loads");
        await Assert.That((resources.Matched, resources.Differs)).IsEqualTo((1L, 0L));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Notifications_are_compared_by_their_id_whatever_the_gap_in_time(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        void V1(string id, int minutes, string type, string message) =>
            fixture.Run($"INSERT INTO {prefix}_notifications (id, created_at, type, sender_user_id, message, expired) VALUES ('{id}', '{At(minutes)}', '{type}', '{Alice}', '{message}', 0)");
        async Task Stored(string id, int minutes, string type, string message) =>
            await Server(app, $"INSERT INTO notifications (id, owner_user_id, version, type, sender_user_id, message, seen, hidden, log_hidden, created_at, fetched_at) VALUES ('{id}', '{Me}', 1, '{type}', '{Alice}', '{message}', true, false, false, '{At(minutes)}', '{At(minutes)}')");
        V1("not_same", 61, "invite", "hello"); await Stored("not_same", 61, "invite", "hello");
        V1("not_late", 62, "invite", "hi"); await Stored("not_late", 90, "invite", "hi");
        V1("not_text", 63, "invite", "one"); await Stored("not_text", 63, "invite", "two");
        V1("not_only_file", 64, "invite", "x");
        await Stored("not_only_server", 65, "invite", "y");
        V1("not_end", 700, "invite", "z"); await Stored("not_end", 700, "invite", "z");

        var report = await CompareAsync(app, fixture.Path);

        var notes = report.Comparisons.Single(c => c.Target == "notifications");
        await Assert.That((notes.Matched, notes.Differs, notes.OnlyInFile, notes.OnlyOnServer)).IsEqualTo((2L, 1L, 1L, 1L));
        await Assert.That(notes.Columns.Keys).IsEquivalentTo(["message"], TUnit.Assertions.Enums.CollectionOrdering.Any);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Notification_history_and_live_counts_use_the_originals_persisted_types_and_rendered_text(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        app.Vrchat.SetMe(Me, "Me");
        await app.LoginAsync();
        await KnowAsync(app);
        var t0 = Second(app.Time.GetUtcNow().AddDays(-3));
        using var fixture = Fixture.Create(t0, Me);
        var prefix = fixture.Prefixes[0];
        string At(int minutes) => Iso(t0.AddMinutes(minutes));
        await Server(app, $"INSERT INTO server_runs (started_at, last_heartbeat_at, stopped_at) VALUES ('{At(0)}', '{At(150)}', '{At(150)}')");
        foreach (var minute in new[] { 60, 120 })
            fixture.Run($"INSERT INTO {prefix}_feed_status (created_at, user_id, display_name, status, previous_status) VALUES ('{At(minute)}', '{Alice}', 'Alice', 'busy', 'active')");

        fixture.Run($"""
            INSERT INTO {prefix}_notifications (id, created_at, type, sender_user_id, message, expired) VALUES
                ('local', '{At(60)}', 'groupChange', 'grp_club', 'Role Officer added', 0),
                ('late', '{At(85)}', 'groupChange', 'grp_club', 'Role Officer removed', 0),
                ('self', '{At(60)}', 'invite', '{Me}', 'self', 0),
                ('end', '{At(120)}', 'invite', '{Alice}', 'end', 0)
            """);
        fixture.Run($"""
            INSERT INTO {prefix}_notifications_v2 (id, created_at, type, message) VALUES
                ('event', '{At(60)}', 'group.event.created', 'Hi!'),
                ('wave', '{At(60)}', 'boop', 'Hello wave')
            """);
        await Server(app, $$"""
            INSERT INTO notifications (id, owner_user_id, version, type, message, details, title, v2_details, seen, hidden, log_hidden, created_at, fetched_at) VALUES
                ('synthetic', '{{Me}}', 1, 'groupChange', 'Role Officer added', '{"groupId":"grp_club"}', null, null, true, false, false, '{{At(61)}}', '{{At(61)}}'),
                ('repeat', '{{Me}}', 1, 'groupChange', 'Role Officer added', '{"groupId":"grp_club"}', null, null, true, false, false, '{{At(62)}}', '{{At(62)}}'),
                ('other', '{{Me}}', 1, 'groupChange', 'Role Officer added', '{"groupId":"grp_other"}', null, null, true, false, false, '{{At(60)}}', '{{At(60)}}'),
                ('early', '{{Me}}', 1, 'groupChange', 'Role Officer removed', '{"groupId":"grp_club"}', null, null, true, false, false, '{{At(80)}}', '{{At(80)}}'),
                ('event', '{{Me}}', 2, 'group.event.created', 'Hiǃ', null, null, null, true, false, false, '{{At(60)}}', '{{At(60)}}'),
                ('wave', '{{Me}}', 2, 'boop', 'Hello', null, 'Hello', '{"emojiId":"default_wave"}', true, false, false, '{{At(60)}}', '{{At(60)}}'),
                ('end', '{{Me}}', 1, 'invite', 'end', null, null, null, true, false, false, '{{At(120)}}', '{{At(120)}}')
            """);
        await Server(app, $"INSERT INTO notifications (id, owner_user_id, version, type, sender_username, message, seen, hidden, log_hidden, created_at, fetched_at) VALUES ('noop', '{Me}', 1, 'groupChange', 'Club', 'Name changed from Club to Club', true, false, false, '{At(60)}', '{At(60)}')");
        foreach (var type in new[] { "friendRequest", "ignoredFriendRequest", "group.announcement" })
            await Server(app, $"INSERT INTO notifications (id, owner_user_id, version, type, message, seen, hidden, log_hidden, created_at, fetched_at) VALUES ('{type}', '{Me}', 1, '{type}', 'skip', true, false, false, '{At(60)}', '{At(60)}')");

        var report = await CompareAsync(app, fixture.Path);
        var history = report.Comparisons.Single(c => c.Target == "notifications");
        var live = report.LiveComparisons.Single(c => c.Target == "notifications");
        await Assert.That(history.Folded).IsEqualTo(0);
        await Assert.That((history.Matched, history.Differs, history.OnlyInFile, history.OnlyOnServer)).IsEqualTo((3L, 0L, 1L, 4L));
        await Assert.That((live.Matched, live.Differs, live.OnlyInFile, live.OnlyOnServer)).IsEqualTo((3L, 0L, 0L, 2L));
        await Assert.That(live.NotificationByType.Count).IsEqualTo(3);
        await Assert.That(live.NotificationByType["groupChange"].OnlyOnServer).IsEqualTo(2);
        await Assert.That(live.NotificationByType["boop"].Matched).IsEqualTo(1);
        await Assert.That(live.NotificationByType["group.event.created"].Matched).IsEqualTo(1);
        await Assert.That(ComparisonReport.ToMarkdown(report)).Contains("| groupChange | 1 | 0 | 0 | 2 |");
    }

    private static Task<ImportReport> CompareAsync(VrcxScenario app, string path) =>
        LegacyImporter.RunAsync(LegacyScenario.Options(app, path) with { Compare = true });

    /// <summary>The server already knows these users, as it does the friends it records.</summary>
    private static async Task KnowAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        foreach (var id in new[] { Alice, Bob, Carol })
            db.Users.Add(new VRCX.Common.VrcxDb.User { Id = id, DisplayName = id[4..] });
        await db.SaveChangesAsync();
    }

    private static Task Server(VrcxScenario app, string sql) => LegacyScenario.ExecuteAsync(app, sql);

    private static async Task<Dictionary<string, long>> CountsAsync(VrcxScenario app)
    {
        var counts = new Dictionary<string, long>();
        foreach (var table in new[] { "users", "accounts", "presence_events", "user_status_changes", "user_bio_changes", "user_avatar_changes", "instances", "worlds", "avatars" })
            counts[table] = long.Parse((await TextAsync(app, $"SELECT count(*) FROM {table}"))!, CultureInfo.InvariantCulture);
        return counts;
    }

    private static DateTimeOffset Second(DateTimeOffset at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>A VRCX.sqlite3 with the original's feed tables for each account, nothing else.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly string _directory;
        private readonly SqliteConnection _db;

        private Fixture(string directory, string[] users)
        {
            _directory = directory;
            Path = System.IO.Path.Combine(directory, "VRCX.sqlite3");
            Prefixes = users.Select(LegacyDatabase.TablePrefix).ToArray();
            _db = new SqliteConnection($"Data Source={Path};Pooling=False");
            _db.Open();
            Run("CREATE TABLE configs (`key` TEXT PRIMARY KEY, `value` TEXT)");
            Run($"INSERT INTO configs (`key`, `value`) VALUES ('config:lastuserloggedin', '{users[0]}')");
            foreach (var user in users) Run($"INSERT INTO configs (`key`, `value`) VALUES ('config:{user}', '1')");
            Run("CREATE TABLE gamelog_location (id INTEGER PRIMARY KEY, created_at TEXT, location TEXT, world_id TEXT, world_name TEXT, time INTEGER, group_name TEXT)");
            Run("CREATE TABLE gamelog_join_leave (id INTEGER PRIMARY KEY, created_at TEXT, type TEXT, display_name TEXT, location TEXT, user_id TEXT, time INTEGER)");
            Run("CREATE TABLE gamelog_video_play (id INTEGER PRIMARY KEY, created_at TEXT, video_url TEXT, video_name TEXT, video_id TEXT, location TEXT, display_name TEXT, user_id TEXT)");
            Run("CREATE TABLE gamelog_portal_spawn (id INTEGER PRIMARY KEY, created_at TEXT, display_name TEXT, location TEXT, user_id TEXT, instance_id TEXT, world_name TEXT)");
            Run("CREATE TABLE gamelog_resource_load (id INTEGER PRIMARY KEY, created_at TEXT, resource_url TEXT, resource_type TEXT, location TEXT)");
            Run("CREATE TABLE avatar_tags (avatar_id TEXT, tag TEXT, color TEXT)");
            Run("CREATE TABLE memos (user_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT)");
            Run("CREATE TABLE world_memos (world_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT)");
            Run("CREATE TABLE avatar_memos (avatar_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT)");
            Run("CREATE TABLE favorite_friend (id INTEGER PRIMARY KEY, user_id TEXT, group_name TEXT, created_at TEXT)");
            Run("CREATE TABLE favorite_world (id INTEGER PRIMARY KEY, world_id TEXT, group_name TEXT, created_at TEXT)");
            Run("CREATE TABLE favorite_avatar (id INTEGER PRIMARY KEY, avatar_id TEXT, group_name TEXT, created_at TEXT)");
            Run("CREATE TABLE favorite_print (id INTEGER PRIMARY KEY, print_id TEXT, created_at TEXT)");
            Run("CREATE TABLE cache_avatar (id TEXT PRIMARY KEY, added_at TEXT, author_id TEXT, author_name TEXT, created_at TEXT, description TEXT, image_url TEXT, name TEXT, release_status TEXT, thumbnail_image_url TEXT, updated_at TEXT, version INTEGER)");
            Run("CREATE TABLE cache_world (id TEXT PRIMARY KEY, added_at TEXT, author_id TEXT, author_name TEXT, created_at TEXT, description TEXT, image_url TEXT, name TEXT, release_status TEXT, thumbnail_image_url TEXT, updated_at TEXT, version INTEGER)");
            Run("CREATE TABLE gamelog_event (id INTEGER PRIMARY KEY, created_at TEXT, data TEXT)");
            Run("CREATE TABLE gamelog_external (id INTEGER PRIMARY KEY, created_at TEXT, message TEXT, display_name TEXT, user_id TEXT, location TEXT)");
            foreach (var prefix in Prefixes)
            foreach (var ddl in new[]
                     {
                         "_feed_gps (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, location TEXT, world_name TEXT, previous_location TEXT, time INTEGER, group_name TEXT)",
                         "_feed_status (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, status TEXT, status_description TEXT, previous_status TEXT, previous_status_description TEXT)",
                         "_feed_bio (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, bio TEXT, previous_bio TEXT, bio_links TEXT, previous_bio_links TEXT)",
                         "_feed_avatar (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, owner_id TEXT, avatar_name TEXT, current_avatar_image_url TEXT, current_avatar_thumbnail_image_url TEXT, previous_current_avatar_image_url TEXT, previous_current_avatar_thumbnail_image_url TEXT)",
                         "_friend_log_history (id INTEGER PRIMARY KEY, created_at TEXT, type TEXT, user_id TEXT, display_name TEXT, previous_display_name TEXT, trust_level TEXT, previous_trust_level TEXT, friend_number INTEGER)",
                         "_avatar_history (avatar_id TEXT PRIMARY KEY, created_at TEXT, time INTEGER)",
                         "_mutual_graph_meta (friend_id TEXT, last_fetched_at TEXT, opted_out INTEGER)",
                         "_mutual_graph_links (friend_id TEXT, mutual_id TEXT)",
                         "_user_profile (user_id TEXT, bio TEXT, bio_links TEXT, updated_at TEXT)",
                         "_moderation (user_id TEXT, updated_at TEXT, display_name TEXT, block INTEGER, mute INTEGER)",
                         "_notes (user_id TEXT, display_name TEXT, note TEXT, created_at TEXT)",
                         "_notifications (id TEXT PRIMARY KEY, created_at TEXT, type TEXT, sender_user_id TEXT, sender_username TEXT, receiver_user_id TEXT, message TEXT, world_id TEXT, world_name TEXT, image_url TEXT, invite_message TEXT, request_message TEXT, response_message TEXT, expired INTEGER)",
                         "_notifications_v2 (id TEXT PRIMARY KEY, created_at TEXT, updated_at TEXT, expires_at TEXT, type TEXT, link TEXT, link_text TEXT, message TEXT, title TEXT, image_url TEXT, seen INTEGER, sender_user_id TEXT, sender_username TEXT, data TEXT, responses TEXT, details TEXT)",
                         "_feed_online_offline (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, type TEXT, location TEXT, world_name TEXT, time INTEGER, group_name TEXT)",
                     })
                Run("CREATE TABLE " + prefix + ddl);
        }

        public string Path { get; }
        public string[] Prefixes { get; }

        public void Run(string sql)
        {
            using var command = _db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public static Fixture Create(DateTimeOffset t0, params string[] users)
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vrcx-compare-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return new Fixture(directory, users);
        }

        public void Dispose()
        {
            _db.Dispose();
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
