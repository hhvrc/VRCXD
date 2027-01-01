using VRCX.Common.Profiling;

namespace VRCX.Common.Tests;

public sealed class RequestMetricsTests
{
    // Every phase duration fell into one bucket: the default boundaries are for milliseconds.
    [Test]
    public async Task Phase_durations_are_bucketed_in_seconds_and_calls_by_count()
    {
        var seconds = RequestMetrics.PhaseDuration.Advice!.HistogramBucketBoundaries!;
        await Assert.That(seconds.Count(b => b < 1)).IsGreaterThanOrEqualTo(8);
        await Assert.That(seconds[^1]).IsEqualTo(30);
        await Assert.That(RequestMetrics.VrchatCalls.Advice!.HistogramBucketBoundaries!).Contains(100);
    }
}
