using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace VRCX.Common.HealthChecks;

/// <summary>Refresh on allowed scrapes so monitoring works without a separate health poller.
/// Keep database calls out of the synchronous OpenTelemetry callbacks.</summary>
public sealed class CollectionMetrics
{
    public const string MeterName = "VRCXD.Collection";
    private static readonly string[] States = ["collecting", "stale", "never_synced", "lost", "inactive"];
    private volatile HealthReport? _report;

    public CollectionMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        meter.CreateObservableGauge("vrcxd_accounts", Counts);
        meter.CreateObservableGauge("vrcxd_oldest_friend_sync_age_seconds", Oldest);
        meter.CreateObservableGauge("vrcxd_health_check_up", Checks);
        meter.CreateObservableGauge("vrcxd_latest_session_loss_timestamp_seconds", LatestLoss);
        meter.CreateObservableGauge("vrcxd_build_info", () => new Measurement<int>(1,
            new KeyValuePair<string, object?>("revision", DeploymentManifest.Current.Revision ?? "unknown"),
            new KeyValuePair<string, object?>("migration", DeploymentManifest.Current.Schema.Latest ?? "none")));
    }

    public void Update(HealthReport report) => _report = report;

    private IEnumerable<CollectionStatus>? Accounts()
    {
        if (_report is not { } report || !report.Entries.TryGetValue(HealthCheckNames.Accounts, out var accounts)
            || accounts.Status == HealthStatus.Unhealthy) return null;
        return accounts.Data.Values.OfType<CollectionStatus>();
    }

    private IEnumerable<Measurement<int>> Counts()
    {
        if (Accounts() is not { } accounts) yield break;
        foreach (var state in States)
            yield return new(accounts.Count(a => a.State == state), new KeyValuePair<string, object?>("state", state));
    }

    private IEnumerable<Measurement<double>> Oldest()
    {
        if (Accounts()?.Where(a => a.SessionValid).Max(a => a.LastFriendSyncAgeSeconds) is { } age)
            yield return new(Math.Max(0, age));
    }

    private IEnumerable<Measurement<long>> LatestLoss()
    {
        if (Accounts() is { } accounts)
            yield return new(accounts.Where(a => a.State == "lost").Max(a => a.SessionLostAt)?.ToUnixTimeSeconds() ?? 0);
    }

    private IEnumerable<Measurement<int>> Checks()
    {
        if (_report is not { } report) yield break;
        foreach (var (name, check) in report.Entries)
            yield return new(check.Status == HealthStatus.Healthy ? 1 : 0, new KeyValuePair<string, object?>("check", name));
    }
}
