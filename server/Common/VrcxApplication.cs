using Serilog;

namespace VRCX.Common;

public static class VrcxApplication
{
    /// <summary>
    /// Set by the integration test harness around building a host: the host's whole configuration
    /// (VRCX:DB:Conn ...). It is an AsyncLocal, not process-wide environment variables, so hosts
    /// build side by side without a lock and each reads its own. Null in production.
    /// </summary>
    public static readonly AsyncLocal<IReadOnlyDictionary<string, string?>?> TestConfiguration = new();

    /// <summary>
    /// The builder every host (API, Cron) starts from: slim Kestrel, the layered appsettings
    /// files (base, Container, Environment, Custom), environment variables (VRCX__DB__CONN ...),
    /// user secrets and Serilog from configuration. Under integration tests (<see cref="TestConfiguration"/>
    /// is set) only the environment and that dictionary are read, so the harness fully controls the configuration.
    /// </summary>
    public static WebApplicationBuilder CreateDefaultBuilder<TProgram>(string[] args) where TProgram : class
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        builder.Configuration.Sources.Clear();
        if (TestConfiguration.Value is { } test)
        {
            builder.Configuration
                .AddEnvironmentVariables()
                .AddInMemoryCollection(test);
        }
        else
        {
            builder.Configuration
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .AddJsonFile("appsettings.Container.json", optional: true, reloadOnChange: false)
                .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: false)
                .AddJsonFile("appsettings.Custom.json", optional: true, reloadOnChange: false)
                .AddEnvironmentVariables()
                .AddUserSecrets<TProgram>(true)
                .AddCommandLine(args);
        }

        var isDevelopment = builder.Environment.IsDevelopment();
        builder.Host.UseDefaultServiceProvider((_, options) =>
        {
            options.ValidateScopes = isDevelopment;
            options.ValidateOnBuild = isDevelopment;
        });

        // Since we use slim builders, this allows for HTTPS during local development
        builder.WebHost.UseKestrelHttpsConfiguration();

        builder.WebHost.ConfigureKestrel(serverOptions =>
        {
            serverOptions.Limits.RequestHeadersTimeout = TimeSpan.FromMilliseconds(3000);
        });

        builder.Host.UseSerilog((context, _, config) => config.ReadFrom.Configuration(context.Configuration));

        return builder;
    }
}
