using VRCX.Common.Services.Ingestion;
using Hangfire;
using Hangfire.Redis.StackExchange;
using StackExchange.Redis;
using Serilog;
using VRCX.API.Mcp;
using VRCX.API.Services;
using VRCX.Common.Services;
using VRCX.API.Utils;
using VRCX.Common;
using VRCX.Common.Extensions;
using VRCX.Common.Services.Presence;
using VRCX.Common.Services.Sessions;

// Inspect an unpacked release before it acquires the instance lock or applies migrations.
if (args is ["--deployment-info"])
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(VRCX.Common.HealthChecks.DeploymentManifest.Current,
        System.Text.Json.JsonSerializerOptions.Web));
    return 0;
}

// The one server process: the HTTP API and the MCP endpoint, the /1/ws websocket that pages and
// the PC agents connect to, the live VRChat pipeline per account, and the Hangfire recurring jobs.
var builder = VrcxApplication.CreateDefaultBuilder<Program>(args.Where(a => a != "--local").ToArray());
var local = args.Contains("--local") || builder.Configuration.GetValue<bool>("VRCX:Local:Enabled");
using var profile = local ? new LocalProfile(builder) : null;

var databaseOptions = builder.RegisterDatabaseOptions(profile?.DirectoryPath);
builder.RegisterImageOptions();
builder.RegisterLegacyImportOptions();
builder.RegisterVrchatOptions();
builder.RegisterKeyOptions();
builder.RegisterErrorReportingOptions();
builder.RegisterAgentUpdateOptions();
builder.RegisterAuthOptions();
builder.RegisterMetricsOptions();
builder.RegisterProfilingOptions();
builder.RegisterWebhookOptions();
var mcpOptions = builder.RegisterMcpOptions();
builder.RegisterSingleInstanceOptions();

builder.Services.AddVrcxDB(databaseOptions);
if (!local) builder.Services.AddVrcxRedis(builder.RegisterRedisOptions());
builder.Services.AddVrcxServices();

// Recurring jobs are registered again on every start. A local process can keep the job
// queue in memory. Jobs are discovered by [CronJob] below. The dashboard is at
// /hangfire and shares the API token requirement.
builder.Services.AddHangfire((services, hangfire) =>
{
    if (local) hangfire.UseInMemoryStorage();
    else hangfire.UseRedisStorage(services.GetRequiredService<IConnectionMultiplexer>(), new RedisStorageOptions { Prefix = "vrcx:hangfire:" });
});
builder.Services.AddHangfireServer(options => options.WorkerCount = 2);

builder.Services.AddHostedService<PipelineService>();
builder.Services.AddHostedService<PendingPresenceService>();
if (!local) builder.Services.AddHostedService<PresencePartitionService>();
builder.Services.AddHostedService<VRCX.Common.Features.ServerRuns.ServerRunRecorder>();
builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options => options.Filters.Add<VrchatReadCache.ClearOnWriteFilter>());
builder.Services.AddHostedService<StubRefreshService>();
builder.Services.AddHostedService<ProfileRefreshService>();
builder.Services.AddHostedService<AutoStatusService>();
builder.Services.AddHostedService<StatusAutomationService>();
builder.Services.AddHostedService<NotificationRouterService>();

// The MCP endpoint for AI assistants (/1/mcp), off unless VRCX:Mcp:Enabled.
if (mcpOptions.Enabled) builder.Services.AddVrcxMcp();

var app = builder.Build();

// Before anything touches the database or VRChat (the migrations, the resumed sessions): a second
// process on this database stops here. The guard lives in the container, which releases it when
// the host stops.
var guard = app.Services.GetRequiredService<SingleInstanceGuard>();
if (profile is not null) await profile.StartAsync(app);
else await guard.AcquireAsync(CancellationToken.None);

// Optional path prefix the API is served under (e.g. "/api" when reverse-proxied on a shared host).
var apiPathBase = builder.Configuration.GetValue<string>("VRCX:Api:PathBase");

app.UseCommonVrcxMiddleware(apiPathBase);

// Beside /1/ws (mapped in UseCommonVrcxMiddleware), behind the same token. It lives in this host
// because its tools are API-side; when disabled the path is simply not mapped and answers 404.
if (mcpOptions.Enabled) app.MapVrcxMcp();

if (!local)
{
    if (!databaseOptions.SkipMigration)
    {
        await app.ApplyPendingVrcxMigrations(databaseOptions);
    }
    else
    {
        Log.Warning("Skipping possible database migrations...");
    }

    // Redis may be empty or behind after a restart: bring it in line with the log before anything reads it.
    // A failure (Redis down at boot, a slow database) must not stop the server: presence falls back to
    // Postgres while Redis is unavailable, and Redis is reconciled again when it comes back.
    try
    {
        var reconciled = await app.Services.GetRequiredService<RedisPresenceCache>().ReconcileAsync(CancellationToken.None);
        Log.Information("{Count} presence entries were restored from the event log", reconciled);
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Could not restore presence into Redis at start-up; continuing, it is put right when Redis is reachable");
    }
}

// Every account that was logged in gets its session back from its cookies before any job runs.
var resumed = await app.Services.GetRequiredService<IAccountSessionManager>().ResumeAllAsync(CancellationToken.None);
Log.Information("Resumed {Count} VRChat session(s)", resumed);

app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [],
    AsyncAuthorization = [new DashboardApiTokenAuth()],
});

var jobManager = app.Services.GetRequiredService<IRecurringJobManagerV2>();
foreach (var cronJob in CronJobCollector.GetAllCronJobs())
{
    jobManager.AddOrUpdate(cronJob.Name, cronJob.Job, cronJob.Schedule);
}

await app.RunAsync();

// Non-zero when the host stopped because the single-instance lock was lost, so a supervisor restarts it.
return guard.Lost ? 1 : 0;

// Expose Program class for integration tests
public partial class Program;
