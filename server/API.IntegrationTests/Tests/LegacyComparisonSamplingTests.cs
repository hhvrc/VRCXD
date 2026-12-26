using VRCX.Common.Features.LegacyImport;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class LegacyComparisonSamplingTests
{
    [Test]
    public async Task Samples_cover_the_stream_and_presence_totals_count_every_finding()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pg = await PgTarget.OpenAsync(app.Database.ConnectionString, CancellationToken.None);
        const string events = """
            SELECT 'usr_' || u, kind, timestamptz '2025-01-01 UTC' + d * interval '1 day', note, NULL::text, value
            FROM generate_series(1, 20) u CROSS JOIN generate_series(1, 20) d
            CROSS JOIN (VALUES
            """;
        var spec = new CompareSpec("feed", "presence_events",
            events + """
                ('online', NULL, 'same'), ('location:here', NULL, 'short'), ('offline', NULL, 'alone')
                ) AS entries(kind, note, value)
                UNION ALL SELECT 'usr_1', 'offline', timestamptz '2025-01-01 UTC' + n * interval '1 second',
                    NULL, NULL, 'busy' FROM generate_series(1, 10000) n
                """,
            events + """
                ('online', NULL, 'same'), ('location:here', NULL, 'long'), ('location:there', NULL, 'alone')
                ) AS entries(kind, note, value)
                UNION ALL SELECT 'usr_active', 'offline', timestamptz '2025-01-02 UTC', 'active', NULL, 'ignored'
                """,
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
