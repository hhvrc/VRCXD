using VRCX.Common.Features.LegacyImport;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class LegacyAvatarComparisonTests
{
    [Test]
    public async Task Rapid_avatar_switches_reserve_the_same_transition_before_time_pairing_and_overwrite()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pg = await PgTarget.OpenAsync(app.Database.ConnectionString, CancellationToken.None);
        // Both switches end at B. Only C to B is present on the server, and it has a stale name.
        // The two switches after it arrived in reverse order. A later change only pairs by time.
        const string select = """
            SELECT 'usr_alice', '', timestamptz '2025-01-01 UTC' + seconds * interval '1 second',
                   NULL::text, id, image, image, previous, name FROM (VALUES
            """;
        const string columns = ") AS events(seconds, id, previous, image, name)";
        var spec = new CompareSpec("feed_avatar", "user_avatar_changes",
            select + """
                (0, NULL, 'A', 'B', 'first'), (10, NULL, 'C', 'B', 'second'),
                (20, NULL, 'B', 'D', 'third'), (30, NULL, 'D', 'E', 'fourth'),
                (600, NULL, 'E', 'F', 'fifth')
                """ + columns,
            select + """
                (2, '1', 'C', 'B', 'old'), (21, '2', 'D', 'E', 'fourth'),
                (31, '3', 'B', 'D', 'third'), (601, '4', 'E', 'X', 'fifth')
                """ + columns,
            [new("image_url"), new("thumbnail_image_url"), new("previous_image_url"), new("avatar_name")]);

        Task<TableComparison> Run(Action<TableComparer.DifferingPair>? overwrite = null) =>
            TableComparer.CompareAsync(pg, spec, TimeSpan.FromMinutes(2), DateTimeOffset.MinValue,
                DateTimeOffset.MaxValue, 10, CancellationToken.None, overwrite);
        var report = await Run();
        await Assert.That((report.Matched, report.Differs, report.OnlyInFile, report.OnlyOnServer)).IsEqualTo((2L, 2L, 1L, 0L));
        await Assert.That(report.SampleOnlyInFile.Single().File["avatar_name"]).IsEqualTo("first");
        var changes = new List<TableComparer.DifferingPair>();
        await Run(changes.Add);
        await Assert.That(changes.Count).IsEqualTo(2);
        var corrected = changes.Single(c => c.ServerKey == "1").Columns.Single();
        await Assert.That(corrected.Column).IsEqualTo("avatar_name");
        await Assert.That(corrected.File).IsEqualTo("second");
        await Assert.That(changes.Single(c => c.ServerKey == "4").Columns.First().File).IsEqualTo("F");
    }

    [Test]
    public async Task Repeated_avatar_transitions_are_consumed_once_and_only_inside_the_window()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pg = await PgTarget.OpenAsync(app.Database.ConnectionString, CancellationToken.None);
        const string select = """
            SELECT 'usr_repeat', '', timestamptz '2025-01-01 UTC' + seconds * interval '1 second',
                   NULL::text, NULL::text, 'B', 'B', 'A' FROM (VALUES
            """;
        var spec = new CompareSpec("feed_avatar", "user_avatar_changes",
            select + "(0), (300), (310), (900)) AS events(seconds)",
            select + "(179), (420), (1021)) AS events(seconds)",
            [new("image_url"), new("thumbnail_image_url"), new("previous_image_url")]);

        var report = await TableComparer.CompareAsync(pg, spec, TimeSpan.FromMinutes(2),
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10, CancellationToken.None);

        await Assert.That((report.Matched, report.OnlyInFile, report.OnlyOnServer)).IsEqualTo((1L, 3L, 2L));
        await Assert.That(report.ClockOffsetMs).IsEqualTo(120000);
    }
}
