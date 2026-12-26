using Microsoft.AspNetCore.DataProtection;
using VRCX.Common.Options;

namespace VRCX.Common.Extensions;

// Each Register* reads one configuration section (VRCX:<Name>, i.e. VRCX__<NAME>__<KEY> as
// environment variables), validates it, registers it as a singleton and hands it back so
// Program.cs can pass it on to the service registrations that need it at build time.
public static class ConfigurationExtensions
{
    public static DatabaseOptions RegisterDatabaseOptions(this WebApplicationBuilder builder, string? localDirectory = null)
    {
        if (localDirectory is not null)
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(localDirectory, "vrcxd.sqlite3"),
                ForeignKeys = true,
                Pooling = false,
                DefaultTimeout = 30,
            };
            return builder.Add(new DatabaseOptions { Local = true, Conn = connection.ToString() });
        }
        var options = builder.Configuration.GetRequiredSection("VRCX:DB").Get<DatabaseOptions>();
        if (options is null)
            throw new InvalidOperationException("Missing or invalid configuration for VRCX:DB.");

        if (string.IsNullOrEmpty(options.Conn)) throw new InvalidOperationException("Missing or invalid connection string (VRCX:DB:Conn).");

        return builder.Add(options);
    }

    public static SingleInstanceOptions RegisterSingleInstanceOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<SingleInstanceOptions>("SingleInstance"));

    public static RedisOptions RegisterRedisOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetRequiredSection("VRCX:Redis").Get<RedisOptions>();
        if (options is null || string.IsNullOrEmpty(options.Conn))
            throw new InvalidOperationException("Missing or invalid configuration for VRCX:Redis");

        return builder.Add(options);
    }

    public static ImageOptions RegisterImageOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<ImageOptions>("Images"));

    public static LegacyImportUploadOptions RegisterLegacyImportOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Read<LegacyImportUploadOptions>("LegacyImport");
        if (options.MaxSize <= 0) throw new InvalidOperationException("VRCX:LegacyImport:MaxSize must be above 0.");
        return builder.Add(options);
    }

    public static VrchatOptions RegisterVrchatOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<VrchatOptions>("Vrchat"));

    public static KeyOptions RegisterKeyOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Read<KeyOptions>("Keys");
        builder.Services.AddDataProtection()
            .SetApplicationName("VRCX")
            .PersistKeysToFileSystem(Directory.CreateDirectory(Path.GetFullPath(options.Dir)));
        return builder.Add(options);
    }

    public static ErrorReportingOptions RegisterErrorReportingOptions(this WebApplicationBuilder builder) =>
        builder.Add(builder.Read<ErrorReportingOptions>("ErrorReporting"));

    public static AgentUpdateOptions RegisterAgentUpdateOptions(this WebApplicationBuilder builder) =>
        builder.Add(builder.Read<AgentUpdateOptions>("AgentUpdate"));

    public static AuthOptions RegisterAuthOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetRequiredSection("VRCX:Auth").Get<AuthOptions>();
        if (options is null || string.IsNullOrWhiteSpace(options.Token))
            throw new InvalidOperationException("Missing API token (VRCX:Auth:Token). Every API caller has to present it.");
        if (options.Token.Length < 16)
            throw new InvalidOperationException("VRCX:Auth:Token must be at least 16 characters.");

        builder.Add(options);
        builder.Services.AddSingleton<VRCX.Common.Authentication.MediaCookie>();
        return options;
    }

    public static WebhookOptions RegisterWebhookOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<WebhookOptions>("Webhooks"));

    public static McpOptions RegisterMcpOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<McpOptions>("Mcp"));

    public static ProfilingOptions RegisterProfilingOptions(this WebApplicationBuilder builder) => builder.Add(builder.Read<ProfilingOptions>("Profiling"));

    public static MetricsOptions RegisterMetricsOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("VRCX:Metrics").Get<MetricsOptions>();

        options = new MetricsOptions
        {
            AllowedNetworks = options?.AllowedNetworks.Count is > 0 ? options.AllowedNetworks : MetricsOptions.PrivateNetworks
        };

        return builder.Add(options);
    }

    /// <summary>The section VRCX:<paramref name="name"/>, or the defaults when it is left out.</summary>
    private static T Read<T>(this WebApplicationBuilder builder, string name) where T : new() =>
        builder.Configuration.GetSection("VRCX:" + name).Get<T>() ?? new T();

    private static T Add<T>(this WebApplicationBuilder builder, T options) where T : class
    {
        builder.Services.AddSingleton(options);
        return options;
    }
}
