using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class ActivityHistoryTests
{
    [Test]
    public async Task Open_stays_skip_simultaneous_and_same_location_joins_and_touching_intervals_do_not_overlap()
    {
        await using var app = await VrcxScenario.StartAsync();
        var account = await app.LoginAsync();
        var at = app.Time.GetUtcNow().AddDays(-1);
        await using (var db = app.CreateDbContext())
        {
            foreach (var world in new[] { "wrld_first", "wrld_second" })
            {
                db.Worlds.Add(new World { Id = world, Name = world, FirstSeenAt = at, UpdatedAt = at });
                db.Instances.Add(new Instance { Location = $"{world}:1", WorldId = world, InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = at });
            }
            void Add(string world, int start, int? end, VisitSource source) =>
                db.InstanceVisits.Add(new InstanceVisit
                {
                    UserId = account, InstanceLocation = $"{world}:1", JoinedAt = at.AddMinutes(start),
                    LeftAt = end is { } minute ? at.AddMinutes(minute) : null, Source = source
                });

            Add("wrld_second", 0, 5, VisitSource.Pipeline);
            Add("wrld_first", 5, null, VisitSource.GameLog);
            Add("wrld_second", 5, 6, VisitSource.GameLog);
            Add("wrld_first", 7, 8, VisitSource.Pipeline);
            Add("wrld_first", 9, 11, VisitSource.GameLog);
            Add("wrld_second", 12, 14, VisitSource.Pipeline);
            Add("wrld_first", 13, 16, VisitSource.Pipeline);
            Add("wrld_second", 15, 19, VisitSource.GameLog);
            await db.SaveChangesAsync();
        }
        var result = await app.GetJsonAsync(app.AccountPath($"users/{account}/activity?days=0"));
        var times = result.GetProperty("selfVisits").EnumerateArray().Select(row => row.GetProperty("time").GetInt64()).Order().ToArray();
        await Assert.That(times).IsEquivalentTo(new long[] { 60000, 120000, 120000, 240000, 300000, 420000 });
    }
}
