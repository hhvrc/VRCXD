using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;
using VRCX.Common.HealthChecks;
using VRCX.Common.Options;
using VRCX.Common.VrcxDb;
using VRCX.Common.Websocket;
using IPNetwork = System.Net.IPNetwork;

namespace VRCX.Common;

public static class VrcxMiddlewareHelper
{
    public static IApplicationBuilder UseCommonVrcxMiddleware(this WebApplication app, string? pathBase = null)
    {
        // Networks allowed to reach the operational endpoints (metrics, health). Defaults to the
        // private ranges, so in-cluster scrapers and container probes work without configuration.
        var metricsOptions = app.Services.GetRequiredService<MetricsOptions>();
        var internalAllowedIpNetworks = metricsOptions.AllowedNetworks.Select(IPNetwork.Parse).ToArray();

        // Mount the whole app under a path prefix (e.g. "/api" when reverse-proxied on a shared host).
        if (!string.IsNullOrWhiteSpace(pathBase))
        {
            app.UsePathBase(NormalizePathBase(pathBase));
        }

        // Health is operational data, gated by the same allow-list as /metrics.
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            if (context.Request.Path.StartsWithSegments(HealthCheckPaths.Health)
                && !IsAllowed(context.Connection.RemoteIpAddress, internalAllowedIpNetworks))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });

        app.UseSerilogRequestLogging(options =>
        {
            // Probes hit the health endpoint every few seconds; drop *successful* ones to Verbose.
            var defaultGetLevel = options.GetLevel;
            options.GetLevel = (context, elapsed, exception) =>
                exception is null
                && context.Response.StatusCode < 400
                && context.Request.Path.StartsWithSegments(HealthCheckPaths.Health)
                    ? LogEventLevel.Verbose
                    : defaultGetLevel(context, elapsed, exception);
        });

        if (app.Environment.IsDevelopment())
        {
            app.Use((context, next) =>
            {
                context.Request.EnableBuffering();
                return next.Invoke();
            });
        }
        app.UseExceptionHandler();

        app.UseCors();

        // After CORS, so a preflight is not timed; inside the exception handler, so a failed
        // request still answers with its timings.
        app.UseMiddleware<VRCX.Common.Profiling.RequestTimingMiddleware>(app.Services.GetService<ProfilingOptions>() ?? new ProfilingOptions());

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromMinutes(1)
        });
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        bool Scrape(HttpContext context) => context.Request.Path == "/metrics"
            && IsAllowed(context.Connection.RemoteIpAddress, internalAllowedIpNetworks);

        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            if (Scrape(context))
            {
                var checks = context.RequestServices.GetRequiredService<HealthCheckService>();
                var metrics = context.RequestServices.GetRequiredService<CollectionMetrics>();
                metrics.Update(await checks.CheckHealthAsync(context.RequestAborted));
            }
            await next(context);
        });
        app.UseOpenTelemetryPrometheusScrapingEndpoint(Scrape);

        app.MapOpenApi("/openapi/{documentName}.json").WithDocumentPerVersion();

        app.MapScalarApiReference("/scalar/viewer", options =>
            options
                .WithOpenApiRoutePattern("/openapi/{documentName}.json")
                .AddDocument("1", "Version 1"));

        // Preserve the original combined report, including HTTP 200 for degraded accounts.
        app.MapHealthChecks(HealthCheckPaths.Health, new HealthCheckOptions { ResponseWriter = WriteHealthReportAsync });
        app.MapHealthChecks(HealthCheckPaths.Health + "/live", new HealthCheckOptions
        {
            Predicate = _ => false,
            ResponseWriter = WriteHealthReportAsync
        });
        app.MapHealthChecks(HealthCheckPaths.Health + "/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(HealthCheckTags.Ready),
            ResponseWriter = WriteHealthReportAsync,
            ResultStatusCodes = { [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable }
        });
        app.MapHealthChecks(HealthCheckPaths.Health + "/accounts", new HealthCheckOptions
        {
            Predicate = registration => registration.Name == HealthCheckNames.Accounts,
            ResponseWriter = WriteHealthReportAsync,
            ResultStatusCodes = { [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable }
        });

        app.MapControllers();

        // The live socket: protobuf frames both ways (game logs, server events, and whatever comes next). Same token as the rest.
        app.Map("/1/ws", (HttpContext context, LiveSocketHandler handler) => handler.HandleAsync(context)).RequireAuthorization();

        return app;
    }

    private static bool IsAllowed(System.Net.IPAddress? remoteIp, IPNetwork[] allowedNetworks) =>
        // In-process test servers and local tooling have no remote address.
        remoteIp is null || allowedNetworks.Any(network => network.Contains(remoteIp));

    private static Task WriteHealthReportAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(HealthReportResponse.From(report));
    }

    private static string NormalizePathBase(string pathBase)
    {
        var trimmed = pathBase.Trim().Trim('/');
        return trimmed.Length == 0 ? "/" : "/" + trimmed;
    }

    public static async Task<IApplicationBuilder> ApplyPendingVrcxMigrations(this IApplicationBuilder app, DatabaseOptions options)
    {
        using var scope = app.ApplicationServices.CreateScope();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("MigrationHelper");

        logger.LogInformation("Running database migrations...");

        await using var migrationContext = new MigrationVrcxContext(app.ApplicationServices.GetRequiredService<Npgsql.NpgsqlDataSource>(), options.Debug, loggerFactory);

        var pendingMigrations = (await migrationContext.Database.GetPendingMigrationsAsync()).ToArray();

        if (pendingMigrations.Length > 0)
        {
            logger.LogInformation("Found pending migrations, applying [{@Migrations}]", string.Join(", ", pendingMigrations));
            await migrationContext.Database.MigrateAsync();
            logger.LogInformation("Applied database migrations... proceeding with startup");

            // A migration may have introduced new Postgres enum types. Npgsql snapshots the type
            // catalog on the runtime data source's first connection; reload it so this process does
            // not need a restart to see them.
            await ReloadRuntimeTypeCatalogAsync(scope.ServiceProvider, logger);
        }
        else
        {
            logger.LogInformation("No pending migrations found, proceeding with startup");
        }

        return app;
    }

    private static async Task ReloadRuntimeTypeCatalogAsync(IServiceProvider services, Microsoft.Extensions.Logging.ILogger logger)
    {
        try
        {
            await using var context = services.GetRequiredService<VrcxContext>();
            var connection = (Npgsql.NpgsqlConnection)context.Database.GetDbConnection();
            await connection.OpenAsync();
            await connection.ReloadTypesAsync();
            logger.LogInformation("Reloaded Npgsql type catalog after applying migrations");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reload Npgsql type catalog after migrations; a restart may be required for new enum types");
        }
    }
}
