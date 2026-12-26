using VRCX.Common.Features.LegacyImport;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class LegacyComparisonSamplingTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Samples_cover_the_stream_and_presence_totals_count_every_finding(bool local)
    {
        await using var app = await LegacyScenario.StartAsync(local);
        await using var pg = await LegacyScenario.OpenTargetAsync(app);
        // Twenty users with each entry on twenty days.
        string Rows(string entries, string more) => $"""
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 10000),
                entries(kind, note, value) AS (VALUES {entries})
            SELECT 'usr_' || u.n, kind, {LegacyScenario.At(local, "d.n", TimeSpan.FromDays(1))}, CAST(note AS text), CAST(NULL AS text), value
            FROM numbers u CROSS JOIN numbers d CROSS JOIN entries WHERE u.n <= 20 AND d.n <= 20
            UNION ALL {more}
            """;
        var spec = new CompareSpec("feed", "presence_events",
            Rows("('online', NULL, 'same'), ('location:here', NULL, 'short'), ('offline', NULL, 'alone')",
                $"SELECT 'usr_1', 'offline', {LegacyScenario.At(local, "n", TimeSpan.FromSeconds(1))}, NULL, NULL, 'busy' FROM numbers"),
            Rows("('online', NULL, 'same'), ('location:here', NULL, 'long'), ('location:there', NULL, 'alone')",
                $"SELECT 'usr_active', 'offline', {LegacyScenario.At(local, "1", TimeSpan.FromDays(1))}, 'active', NULL, 'ignored'"),
            [new("duration")], IgnoreUnpairedServerNote: "active");

        Task<TableComparison> Run(int limit) => TableComparer.CompareAsync(pg, spec, TimeSpan.Zero,
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, limit, CancellationToken.None);

        var result = await Run(20);
        await Assert.That(result.Notes.Any(note => note.StartsWith("400 of 400 differing presence pairs", StringComparison.Ordinal))).IsTrue();
        await Assert.That(result.PresenceByKind.Count).IsEqualTo(3);
        await Assert.That(result.PresenceByKind["online"].Matched).IsEqualTo(400);
        await Assert.That(result.PresenceByKind["location"].Differs).IsEqualTo(400);
        await Assert.That(result.PresenceByKind["location"].OnlyOnServer).IsEqualTo(400);
        await Assert.That(result.PresenceByKind["offline"].OnlyInFile).IsEqualTo(10400);
        await Assert.That(result.PresenceByKind["offline"].OnlyOnServer).IsEqualTo(0);
        foreach (var rows in new[] { result.SampleDiffers, result.SampleOnlyInFile, result.SampleOnlyOnServer })
        {
            await Assert.That(rows.Count).IsEqualTo(20);
            await Assert.That(rows.Select(r => r.UserId).Distinct().Count()).IsEqualTo(20);
            await Assert.That(rows.Select(r => r.At.Date).Distinct().Count()).IsGreaterThan(5);
        }
        var again = await Run(20);
        await Assert.That(again.SampleDiffers.Select(r => (r.UserId, r.At)).SequenceEqual(
            result.SampleDiffers.Select(r => (r.UserId, r.At)))).IsTrue();
        var spare = await Run(60);
        await Assert.That(spare.SampleOnlyInFile.Select(r => (r.UserId, r.At)).Distinct().Count()).IsEqualTo(60);
        var noSamples = await Run(0);
        await Assert.That(noSamples.SampleDiffers.Count).IsEqualTo(0);
        await Assert.That(noSamples.Differs).IsEqualTo(400);
    }
}
