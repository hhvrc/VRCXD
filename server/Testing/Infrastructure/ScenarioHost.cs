using Hangfire;
using Hangfire.Redis.StackExchange;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;
using StackExchange.Redis;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;
using VRCX.Testing.FakeVrchat;

namespace VRCX.Testing.Infrastructure;

/// <summary>What one host needs: its own database, Redis database, fake VRChat, clock and log sink.</summary>
internal sealed record ScenarioHostSettings(
    string DatabaseConnection,
    string RedisConnection,
    string ApiToken,
    string ImageDirectory,
    FakeVrchatApi Vrchat,
    ScenarioClock Time,
    CapturedLogs Logs,
    int? KestrelPort,
    Action<IServiceCollection>? ConfigureServices,
    SyncTracker Syncs,
    bool EnableMcp,
    SqlCommandCounter Sql,
    FakeWebhookReceiver Webhooks,
    bool Migrate,
    bool SingleInstanceGuard,
    TimeSpan SingleInstanceWait,
    TimeSpan SingleInstanceCheck,
    bool Local = false);

/// <summary>
/// The real API (its Program) on a TestServer, or on Kestrel for the browser tests. VRChat is the
/// fake, the clock is the scenario's, and the background loops (pipeline sockets, Hangfire
/// workers, refresh timers) are not started: the scenario drives each of those explicitly so
/// nothing races the assertions.
/// </summary>
internal sealed class ScenarioHost(ScenarioHostSettings settings) : WebApplicationFactory<Program>
{
    // Not for correctness (each host reads its own configuration): building a host costs seconds of
    // CPU, and a burst of dozens at the start of a run starves the tests already running into their
    // own timeouts (Redis' five seconds, a sync's thirty).
    private static readonly SemaphoreSlim Builds = new(Math.Max(2, Environment.ProcessorCount / 4));

    private static string? FindApiDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var api = Path.Combine(dir.FullName, "API");
            if (File.Exists(Path.Combine(api, "API.csproj"))) return api;
        }
        return null;
    }

    public static async Task<ScenarioHost> StartAsync(ScenarioHostSettings settings)
    {
        var host = new ScenarioHost(settings);
        await Builds.WaitAsync();
        try
        {
            VRCX.Common.VrcxApplication.TestConfiguration.Value = new Dictionary<string, string?>
            {
                ["VRCX:Local:Port"] = settings.KestrelPort?.ToString(),
                ["VRCX:Local:Enabled"] = settings.Local.ToString(),
                ["VRCX:Local:Directory"] = settings.ImageDirectory,
                ["VRCX:DB:Conn"] = settings.DatabaseConnection,
                ["VRCX:DB:SkipMigration"] = settings.Migrate ? "false" : "true",
                ["VRCX:DB:Debug"] = "false",
                ["VRCX:Redis:Conn"] = settings.RedisConnection,
                ["VRCX:Auth:Token"] = settings.ApiToken,
                ["VRCX:Images:Dir"] = settings.ImageDirectory,
                ["VRCX:Keys:Dir"] = Path.Combine(settings.ImageDirectory, "keys"),
                ["VRCX:LegacyImport:Dir"] = Path.Combine(settings.ImageDirectory, "legacy-import"),
                ["VRCX:SingleInstance:Enabled"] = settings.SingleInstanceGuard ? "true" : "false",
                ["VRCX:SingleInstance:Wait"] = settings.SingleInstanceWait.ToString("c"),
                ["VRCX:SingleInstance:Check"] = settings.SingleInstanceCheck.ToString("c"),
                ["VRCX:Mcp:Enabled"] = settings.EnableMcp ? "true" : "false",
            };
            // A test project gets its content root from the attribute Mvc.Testing generates into
            // it; a plain app using the harness (Testing.E2EHost) has none, so point it at API/.
            const string contentRootVariable = "ASPNETCORE_TEST_CONTENTROOT_VRCX_API";
            if (Environment.GetEnvironmentVariable(contentRootVariable) is null && FindApiDirectory() is { } apiDirectory)
                Environment.SetEnvironmentVariable(contentRootVariable, apiDirectory);
            if (settings.KestrelPort is { } port)
            {
                host.UseKestrel(port);
                host.StartServer();
            }
            else
            {
                _ = host.Server;
            }
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
        finally
        {
            Builds.Release();
            VRCX.Common.VrcxApplication.TestConfiguration.Value = null;
        }
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // The static logger stays out of it. Left to its default, Serilog makes this host's logger
            // the process-wide Log.Logger and has every category logger pick up whichever one is
            // there when it is first used: with scenarios side by side that is another scenario's, or,
            // once any host has stopped and closed it, none.
            services.AddSerilog(configuration => configuration
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("System", LogEventLevel.Warning)
                .MinimumLevel.Override("Hangfire", LogEventLevel.Warning)
                .WriteTo.Sink(settings.Logs), preserveStaticLogger: true);
        });

        builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IVrchatClientFactory>(settings.Vrchat));
            services.Replace(ServiceDescriptor.Singleton<VRCX.Common.Services.Images.IImageFetcher>(settings.Vrchat.Images));
            services.AddSingleton(_ => new FakeVrchatStatus());
            services.AddHttpClient(VRCX.Common.Services.VrchatStatus.ClientName)
                .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<FakeVrchatStatus>());
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(settings.Time));
            services.Replace(ServiceDescriptor.Singleton(settings.Time));
            services.ConfigureDbContext<VRCX.Common.VrcxDb.VrcxContext>((_, options) => options.AddInterceptors(settings.Sql));
            // The owner's webhooks end at the scenario's receiver, and their host names are not looked up.
            services.Replace(ServiceDescriptor.Singleton<VRCX.Common.Features.Notifications.Webhooks.IWebhookHostResolver>(settings.Webhooks));
            services.AddHttpClient(VRCX.Common.Features.Notifications.Webhooks.WebhookSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => settings.Webhooks);
            // IHttpClientFactory starts a timer for the lifetime of each handler it makes, and the runtime
            // holds a timer until it fires: two minutes in which a stopped host, and all it held, could
            // not be collected. A scenario lives for one test, so its handlers never need renewing.
            services.ConfigureHttpClientDefaults(client => client.SetHandlerLifetime(Timeout.InfiniteTimeSpan));
            services.AddSingleton<AccountSyncService>();
            services.Replace(ServiceDescriptor.Singleton<IAccountSyncService>(sp => new TrackedAccountSyncService(sp.GetRequiredService<AccountSyncService>(), settings.Syncs)));

            // Hangfire normally resolves JobStorage.Current, which another host can replace and
            // dispose while this one registers its jobs. Its Redis storage also defaults to database
            // zero, so even separate connections would contend for the same recurring job locks.
            if (!settings.Local) services.Replace(ServiceDescriptor.Singleton<JobStorage>(sp =>
            {
                var redis = sp.GetRequiredService<IConnectionMultiplexer>();
                return new RedisStorage(redis, new RedisStorageOptions { Prefix = "vrcx:hangfire:", Db = redis.GetDatabase().Database });
            }));

            // The server's own loops and Hangfire's workers stay off; the web host (Kestrel or
            // the TestServer) must stay.
            services.RemoveAll(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType?.Namespace?.StartsWith("Microsoft.", StringComparison.Ordinal) != true);

            settings.ConfigureServices?.Invoke(services);
        });
    }
}

internal static class ServiceCollectionRemoveExtensions
{
    public static void RemoveAll(this IServiceCollection services, Func<ServiceDescriptor, bool> match)
    {
        for (var i = services.Count - 1; i >= 0; i--)
            if (match(services[i])) services.RemoveAt(i);
    }
}
