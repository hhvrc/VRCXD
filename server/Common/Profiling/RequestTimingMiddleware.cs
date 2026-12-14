using System.Globalization;
using System.Text;
using VRCX.Common.Options;
using VRCX.Vrchat;

namespace VRCX.Common.Profiling;

/// <summary>
/// Times every API request: where it waited on VRChat's pace or an account's sync lock, how long
/// VRChat, the database and Redis took, and the whole. The result goes out as a Server-Timing header
/// (browser dev tools show it under Timing, and the web client keeps the slow ones), into
/// <see cref="RequestMetrics"/>, and into the log when the request was slower than
/// <see cref="ProfilingOptions.SlowRequestMs"/>.
/// </summary>
public sealed class RequestTimingMiddleware(RequestDelegate next, ProfilingOptions options, ILogger<RequestTimingMiddleware> logger)
{
    public const string HeaderName = "Server-Timing";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!Applies(context))
        {
            await next(context);
            return;
        }

        var started = RequestTimings.Now();
        var timings = RequestTimings.Start();
        var redis = RedisRequestProfiler.Begin();
        context.Response.OnStarting(() =>
        {
            // Redis is added up here, when the response starts: its session can be read only once.
            AddRedis(timings, redis);
            if (options.ServerTiming)
            {
                context.Response.Headers[HeaderName] = Header(timings.Read(), RequestTimings.Since(started));
                context.Response.Headers["Timing-Allow-Origin"] = "*";
            }
            return Task.CompletedTask;
        });

        // The status to log when the request ends in an exception, which has set none yet.
        int? thrown = null;
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            // A browser that left the page cancels what the request was waiting on. That is not a
            // server error, and the request log calls it 499 too.
            thrown = ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested
                ? StatusCodes.Status499ClientClosedRequest
                : StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            var total = RequestTimings.Since(started);
            AddRedis(timings, redis);
            var snapshot = timings.Finish();
            var route = Route(context);
            Record(snapshot, route);
            if (options.SlowRequestMs > 0 && total.TotalMilliseconds >= options.SlowRequestMs)
                LogSlow(context, route, thrown ?? context.Response.StatusCode, total, snapshot);
        }
    }

    /// <summary>
    /// The API's requests, not the live socket or MCP's event stream, which last as long as they are
    /// open, and not /metrics or /health.
    /// </summary>
    private static bool Applies(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/1")
        && !context.WebSockets.IsWebSocketRequest
        && !context.Request.Path.StartsWithSegments("/1/ws")
        && !context.Request.Path.StartsWithSegments("/1/mcp");

    private static void AddRedis(RequestTimings timings, RedisRequestProfiler.Scope redis)
    {
        var (commands, took) = redis.Finish();
        timings.AddRedis(commands, took);
    }

    /// <summary>The route template; the path with its ids taken out when no endpoint matched.</summary>
    private static string Route(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } template }
            ? template
            : RequestTimings.TemplatePath(context.Request.Path.Value ?? "");

    /// <summary>
    /// <c>pace;dur=0, lock;dur=0, vrchat;dur=312.4;desc="2 calls", db;dur=4.1;desc="5 queries",
    /// redis;dur=0.3;desc="1 command", total;dur=330.2</c>. Every phase is always there, so a
    /// reader can tell "none" from "not measured".
    /// </summary>
    public static string Header(RequestTimings.Snapshot s, TimeSpan total)
    {
        var header = new StringBuilder();
        void Metric(string name, TimeSpan took, string? desc = null)
        {
            if (header.Length > 0) header.Append(", ");
            header.Append(name).Append(";dur=").Append(Math.Round(took.TotalMilliseconds, 1).ToString(CultureInfo.InvariantCulture));
            if (desc is not null) header.Append(";desc=\"").Append(desc).Append('"');
        }
        Metric("pace", s.Pace);
        Metric("lock", s.SyncLock);
        Metric("vrchat", s.Vrchat, Count(s.VrchatCalls, "call"));
        Metric("db", s.Db, Count(s.DbCommands, "query", "queries"));
        Metric("redis", s.Redis, Count(s.RedisCommands, "command"));
        // Only the image proxy has these, so the other requests' headers stay as they were.
        if (s.Image is { } image)
        {
            Metric("image-queue", image.Queued);
            Metric("image", image.Fetched, image.Outcome);
        }
        Metric("total", total);
        return header.ToString();
    }

    private static string Count(int n, string one, string? many = null) =>
        n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many ?? one + "s");

    private static void Record(RequestTimings.Snapshot s, string route)
    {
        var tag = new KeyValuePair<string, object?>("http.route", route);
        void Phase(string phase, TimeSpan took) =>
            RequestMetrics.PhaseDuration.Record(took.TotalSeconds, new KeyValuePair<string, object?>("phase", phase), tag);
        Phase("pace", s.Pace);
        Phase("lock", s.SyncLock);
        Phase("vrchat", s.Vrchat);
        Phase("db", s.Db);
        Phase("redis", s.Redis);
        if (s.Image is { } image)
        {
            Phase("image-queue", image.Queued);
            Phase("image", image.Fetched);
        }
        RequestMetrics.VrchatCalls.Record(s.VrchatCalls, tag);
    }

    private void LogSlow(HttpContext context, string route, int status, TimeSpan total, RequestTimings.Snapshot s)
    {
        var endpoints = string.Join(", ", s.VrchatEndpoints.Select(e => e.Calls == 1 ? e.Endpoint : $"{e.Endpoint} x{e.Calls}"));
        logger.LogWarning(
            "Slow request {Method} {Route} answered {StatusCode} in {TotalMs:0} ms: pace {PaceMs:0} ms, sync lock {LockMs:0} ms, " +
            "VRChat {VrchatMs:0} ms in {VrchatCalls} calls [{VrchatEndpoints}], database {DbMs:0} ms in {DbCommands} queries, " +
            "Redis {RedisMs:0} ms in {RedisCommands} commands, image {ImageOutcome} queued {ImageQueuedMs:0} ms fetched {ImageFetchedMs:0} ms",
            context.Request.Method, route, status, total.TotalMilliseconds, s.Pace.TotalMilliseconds, s.SyncLock.TotalMilliseconds,
            s.Vrchat.TotalMilliseconds, s.VrchatCalls, endpoints, s.Db.TotalMilliseconds, s.DbCommands,
            s.Redis.TotalMilliseconds, s.RedisCommands,
            s.Image?.Outcome ?? "none", s.Image?.Queued.TotalMilliseconds ?? 0, s.Image?.Fetched.TotalMilliseconds ?? 0);
    }
}
