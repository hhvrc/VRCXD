using VRCX.Common.Features.LegacyImport;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class LegacyAvatarComparisonTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Rapid_avatar_switches_reserve_the_same_transition_before_time_pairing_and_overwrite(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await using var pg = await LegacyScenario.OpenTargetAsync(app);
        // Both switches end at B. Only C to B is present on the server, and it has a stale name.
        // The two switches after it arrived in reverse order. A later change only pairs by time.
        string Rows(string values) => $"""
            WITH events(seconds, id, previous, image, name) AS (VALUES {values})
            SELECT 'usr_alice', '', {LegacyScenario.At(local, "seconds", TimeSpan.FromSeconds(1))},
                   CAST(NULL AS text), CAST(id AS text), image, image, previous, name FROM events
            """;
        var spec = new CompareSpec("feed_avatar", "user_avatar_changes",
            Rows("""
                (0, NULL, 'A', 'B', 'first'), (10, NULL, 'C', 'B', 'second'),
                (20, NULL, 'B', 'D', 'third'), (30, NULL, 'D', 'E', 'fourth'),
                (600, NULL, 'E', 'F', 'fifth')
                """),
            Rows("""
                (2, '1', 'C', 'B', 'old'), (21, '2', 'D', 'E', 'fourth'),
                (31, '3', 'B', 'D', 'third'), (601, '4', 'E', 'X', 'fifth')
                """),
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task Repeated_avatar_transitions_are_consumed_once_and_only_inside_the_window(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await using var pg = await LegacyScenario.OpenTargetAsync(app);
        string Rows(string values) => $"""
            WITH events(seconds) AS (VALUES {values})
            SELECT 'usr_repeat', '', {LegacyScenario.At(local, "seconds", TimeSpan.FromSeconds(1))},
                   CAST(NULL AS text), CAST(NULL AS text), 'B', 'B', 'A' FROM events
            """;
        var spec = new CompareSpec("feed_avatar", "user_avatar_changes",
            Rows("(0), (300), (310), (900)"),
            Rows("(179), (420), (1021)"),
            [new("image_url"), new("thumbnail_image_url"), new("previous_image_url")]);

        var report = await TableComparer.CompareAsync(pg, spec, TimeSpan.FromMinutes(2),
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10, CancellationToken.None);

        await Assert.That((report.Matched, report.OnlyInFile, report.OnlyOnServer)).IsEqualTo((1L, 3L, 2L));
        await Assert.That(report.ClockOffsetMs).IsEqualTo(120000);
    }
}
