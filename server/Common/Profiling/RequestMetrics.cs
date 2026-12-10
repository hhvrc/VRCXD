using System.Diagnostics.Metrics;

namespace VRCX.Common.Profiling;

/// <summary>Where API requests spend their time, per phase and route, on /metrics.</summary>
public static class RequestMetrics
{
    public const string MeterName = "VRCX.Requests";
    private static readonly Meter Meter = new(MeterName);

    /// <summary>
    /// One value per request and phase (pace, lock, vrchat, db, redis), tagged with the phase and the
    /// route template. The whole request is ASP.NET Core's own <c>http.server.request.duration</c>.
    /// </summary>
    public static readonly Histogram<double> PhaseDuration =
        Meter.CreateHistogram<double>("vrcx.request.phase.duration", unit: "s", description: "Time an API request spent in one phase: VRChat's pace, the account's sync lock, VRChat, the database or Redis");

    /// <summary>VRChat requests one API request made.</summary>
    public static readonly Histogram<int> VrchatCalls =
        Meter.CreateHistogram<int>("vrcx.request.vrchat.calls", unit: "{call}", description: "Requests to VRChat made by one API request");
}
