using VRCX.Common.Features.ServerRuns;

namespace VRCX.Common.Features.LegacyImport;

/// <summary>Whether the server was running at a moment, as far as it recorded.</summary>
public enum Uptime
{
    /// <summary>Before the first recorded run: nobody wrote the uptime down yet, so a gap there is unknown, never "up".</summary>
    Unknown,
    Up,
    Down,
}

/// <summary>
/// The server's own record of when it ran (<c>server_runs</c>), to tell a row the server missed
/// because it was off from one it missed while it was on. A run ends at its clean stop, or at its
/// last heartbeat plus one beat when it was cut off, so a moment within one heartbeat of the end is
/// still "up".
/// </summary>
public sealed class ServerUptime(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> runs)
{
    public static readonly ServerUptime None = new([]);

    internal DateTimeOffset? FirstStart { get; } = runs.Count == 0 ? null : runs.Min(r => r.Start);

    public Uptime At(DateTimeOffset at)
    {
        if (FirstStart is null || at < FirstStart) return Uptime.Unknown;
        return runs.Any(r => at >= r.Start && at <= r.End) ? Uptime.Up : Uptime.Down;
    }

    public static async Task<ServerUptime> ReadAsync(PgTarget pg, CancellationToken ct)
    {
        var heartbeat = ServerRunRecorder.Heartbeat;
        var rows = await pg.QueryAsync("SELECT started_at, last_heartbeat_at, stopped_at FROM server_runs ORDER BY started_at",
            r => (Start: r.GetFieldValue<DateTimeOffset>(0), End: r.IsDBNull(2) ? r.GetFieldValue<DateTimeOffset>(1) + heartbeat : r.GetFieldValue<DateTimeOffset>(2)), ct);
        return new ServerUptime(rows);
    }
}
