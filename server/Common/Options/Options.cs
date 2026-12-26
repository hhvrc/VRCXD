namespace VRCX.Common.Options;

/// <summary>VRCX:DB</summary>
public sealed class DatabaseOptions
{
    public bool Local { get; internal init; }
    public required string Conn { get; init; }
    /// <summary>True for hosts that do not own the schema (Cron) and for integration tests, which migrate once up front.</summary>
    public bool SkipMigration { get; init; }
    public bool Debug { get; init; }
}

/// <summary>
/// VRCX:SingleInstance - the guard that keeps a second server process off the same database (see
/// SingleInstanceGuard). The server is one process by design; it is only off for the test harness.
/// </summary>
public sealed class SingleInstanceOptions
{
    public bool Enabled { get; init; } = true;
    /// <summary>How long a start waits for the previous process to let go, as a rolling update overlaps one.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How often the held connection is checked; a dead one stops the host.</summary>
    public TimeSpan Check { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>VRCX:Redis - current presence and other short-lived state. Everything durable stays in Postgres.</summary>
public sealed class RedisOptions
{
    public required string Conn { get; init; }
}

/// <summary>VRCX:Images - where VRChat's images are kept on disk.</summary>
public sealed class ImageOptions
{
    public string Dir { get; init; } = "image-cache";
}

/// <summary>
/// VRCX:LegacyImport - where an original VRCX database uploaded from the Settings page is kept
/// until it has been imported. These files are often larger than 700 MB, so put this on a disk with
/// room; it is emptied once an import has finished.
/// </summary>
public sealed class LegacyImportUploadOptions
{
    public string Dir { get; init; } = "legacy-import";
    /// <summary>The largest file taken, in bytes.</summary>
    public long MaxSize { get; init; } = 8L * 1024 * 1024 * 1024;
}

/// <summary>
/// VRCX:Keys - where the keys that encrypt stored VRChat session cookies are kept. Outside the
/// database on purpose: a database dump alone must not be enough to sign in as the account.
/// Losing the keys only means logging in to VRChat again.
/// </summary>
public sealed class KeyOptions
{
    public string Dir { get; init; } = "keys";
}

/// <summary>
/// VRCX:ErrorReporting - where opted-in clients send error reports (a Sentry DSN). Unset means
/// error reporting is off: no client asks for consent and nothing is sent anywhere.
/// </summary>
public sealed class ErrorReportingOptions
{
    public string? Dsn { get; init; }
}

/// <summary>
/// VRCX:AgentUpdate - where the agent builds this server hands out are kept (publish.yml bakes them
/// into the API image at /app/agent). Empty or missing means the agents are not updated.
/// </summary>
public sealed class AgentUpdateOptions
{
    public string Dir { get; init; } = "agent";
}

/// <summary>VRCX:Auth - the one shared token every API caller presents.</summary>
public sealed class AuthOptions
{
    public required string Token { get; init; }
}

/// <summary>
/// VRCX:Vrchat - extra hosts a custom development endpoint may use, besides VRChat's own domains.
/// The server sends the account's session to that endpoint, so only list hosts you trust.
/// </summary>
public sealed class VrchatOptions
{
    public IReadOnlyList<string> EndpointHosts { get; init; } = [];
}

/// <summary>VRCX:Metrics - networks allowed to read /metrics and /health. Private ranges by default.</summary>
public sealed class MetricsOptions
{
    /// <summary>Loopback and the private IPv4 and IPv6 ranges: the networks allowed when none are configured.</summary>
    public static readonly IReadOnlyList<string> PrivateNetworks =
    [
        "127.0.0.0/8", "::1/128", "::ffff:127.0.0.0/8",
        "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16",
        "fc00::/7", "fe80::/10",
    ];

    public IReadOnlyList<string> AllowedNetworks { get; init; } = [];
}

/// <summary>
/// VRCX:Profiling - how the server reports where an API request's time went. On by default: the
/// server has one owner, and the header names only phases and counts, never what was asked for.
/// </summary>
public sealed class ProfilingOptions
{
    /// <summary>Send a Server-Timing header (pace, lock, vrchat, db, redis, total) with every API response.</summary>
    public bool ServerTiming { get; init; } = true;

    /// <summary>Log a warning with the breakdown for requests that took at least this many milliseconds; 0 turns it off.</summary>
    public int SlowRequestMs { get; init; } = 1000;
}

/// <summary>
/// VRCX:Mcp - the Model Context Protocol endpoint at /1/mcp, for AI assistants. Off unless enabled:
/// it hands the stored friend history to whatever client holds the API token.
/// </summary>
public sealed class McpOptions
{
    public bool Enabled { get; init; }
}

/// <summary>
/// VRCX:Webhooks - where the owner's webhooks may point. By default only https addresses out on the
/// internet: a webhook's address is typed into the web client, and the server posts to it from
/// inside its own network.
/// </summary>
public sealed class WebhookOptions
{
    /// <summary>
    /// Also allow loopback and the private ranges, over https or plain http: for a receiver on the
    /// same machine or LAN (ntfy, Gotify, Home Assistant). Link-local and metadata addresses stay refused.
    /// </summary>
    public bool AllowPrivateAddresses { get; init; }
}
