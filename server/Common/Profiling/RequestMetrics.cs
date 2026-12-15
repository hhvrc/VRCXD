using System.Diagnostics.Metrics;

namespace VRCX.Common.Profiling;

/// <summary>Where API requests spend their time, per phase and route, on /metrics.</summary>
public static class RequestMetrics
{
    public const string MeterName = "VRCX.Requests";
    private static readonly Meter Meter = new(MeterName);

    // The default buckets (0, 5, 10, 25, ... 10000) are sized for milliseconds: in seconds, every
    // request fell into the first one. These are OpenTelemetry's for HTTP durations, carried on to
    // the half minute an image download may take.
    private static readonly InstrumentAdvice<double> Seconds = new()
    {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10, 30],
    };

    // Most requests make no call or one; "mark all seen" makes one per notification.
    private static readonly InstrumentAdvice<int> Calls = new() { HistogramBucketBoundaries = [0, 1, 2, 3, 5, 10, 25, 50, 100, 250] };

    /// <summary>
    /// One value per request and phase (pace, lock, vrchat, db, redis), tagged with the phase and the
    /// route template. The whole request is ASP.NET Core's own <c>http.server.request.duration</c>.
    /// </summary>
    public static readonly Histogram<double> PhaseDuration =
        Meter.CreateHistogram<double>("vrcx.request.phase.duration", unit: "s", description: "Time an API request spent in one phase: VRChat's pace, the account's sync lock, VRChat, the database or Redis", tags: null, advice: Seconds);

    /// <summary>VRChat requests one API request made.</summary>
    public static readonly Histogram<int> VrchatCalls =
        Meter.CreateHistogram<int>("vrcx.request.vrchat.calls", unit: "{call}", description: "Requests to VRChat made by one API request", tags: null, advice: Calls);
}
