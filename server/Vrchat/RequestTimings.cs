using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VRCX.Vrchat;

/// <summary>
/// Where the time of one API request went: waiting on VRChat's pace, talking to VRChat, the
/// database and Redis. The server's request middleware starts one per request and reads it back
/// for the Server-Timing header and the slow-request log. It also takes the wait for an account's
/// sync lock. The code that waits or talks adds to
/// <see cref="Current"/>, which is null outside a request (a sync job, the pipeline), so their
/// work costs nothing and lands nowhere.
/// </summary>
/// <remarks>
/// It lives here, beside <see cref="VrchatThrottlingHandler"/>, because that handler is the
/// lowest layer that sees the pace and VRChat's answers and this project references nothing.
/// Work a request starts and leaves running (a sync it kicks off) carries the request's
/// execution context; once the request has finished, that work adds nothing any more.
/// </remarks>
public sealed class RequestTimings
{
    private static readonly AsyncLocal<RequestTimings?> Scope = new();

    /// <summary>The running request's timings, or null outside a request or once it has finished.</summary>
    public static RequestTimings? Current => Scope.Value is { IsFinished: false } timings ? timings : null;

    /// <summary>Starts a request's timings and makes them <see cref="Current"/> for the code it calls.</summary>
    public static RequestTimings Start()
    {
        var timings = new RequestTimings();
        Scope.Value = timings;
        return timings;
    }

    private long _paceTicks, _lockTicks, _vrchatTicks, _dbTicks, _redisTicks;
    private int _vrchatCalls, _dbCommands, _redisCommands, _finished;
    private readonly ConcurrentDictionary<string, int> _endpoints = new();
    private ImageTiming? _image;

    public bool IsFinished => Volatile.Read(ref _finished) != 0;

    /// <summary>Time a VRChat request waited before it could go out: the pace, a Retry-After pause, a 429 back-off.</summary>
    public void AddPace(TimeSpan waited)
    {
        if (IsFinished || waited <= TimeSpan.Zero) return;
        Interlocked.Add(ref _paceTicks, waited.Ticks);
    }

    /// <summary>Time a request waited for an account's sync lock, behind a sync already running.</summary>
    public void AddSyncLock(TimeSpan waited)
    {
        if (IsFinished || waited <= TimeSpan.Zero) return;
        Interlocked.Add(ref _lockTicks, waited.Ticks);
    }

    /// <summary>One request sent to VRChat and how long it took to be answered.</summary>
    public void AddVrchatCall(string method, Uri? uri, TimeSpan took)
    {
        if (IsFinished) return;
        Interlocked.Add(ref _vrchatTicks, took.Ticks);
        Interlocked.Increment(ref _vrchatCalls);
        _endpoints.AddOrUpdate($"{method} {TemplatePath(VrchatPath(uri))}", 1, (_, n) => n + 1);
    }

    public void AddDbCommand(TimeSpan took)
    {
        if (IsFinished) return;
        Interlocked.Add(ref _dbTicks, took.Ticks);
        Interlocked.Increment(ref _dbCommands);
    }

    public void AddRedis(int commands, TimeSpan took)
    {
        if (IsFinished || commands <= 0) return;
        Interlocked.Add(ref _redisTicks, took.Ticks);
        Interlocked.Add(ref _redisCommands, commands);
    }

    /// <summary>
    /// What the image proxy did for this request: served it from disk, waited for a download (its
    /// own or one another request started), or skipped one that failed a moment ago.
    /// </summary>
    public void SetImage(ImageTiming image)
    {
        if (IsFinished) return;
        Volatile.Write(ref _image, image);
    }

    /// <summary>What has been added so far.</summary>
    public Snapshot Read() => new(
        TimeSpan.FromTicks(Interlocked.Read(ref _paceTicks)),
        TimeSpan.FromTicks(Interlocked.Read(ref _lockTicks)),
        TimeSpan.FromTicks(Interlocked.Read(ref _vrchatTicks)), Volatile.Read(ref _vrchatCalls),
        _endpoints.ToArray().OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal).Select(e => new EndpointCount(e.Key, e.Value)).ToList(),
        TimeSpan.FromTicks(Interlocked.Read(ref _dbTicks)), Volatile.Read(ref _dbCommands),
        TimeSpan.FromTicks(Interlocked.Read(ref _redisTicks)), Volatile.Read(ref _redisCommands),
        Volatile.Read(ref _image));

    /// <summary>Stops taking additions (from work the request left running) and returns what was added.</summary>
    public Snapshot Finish()
    {
        Volatile.Write(ref _finished, 1);
        return Read();
    }

    public sealed record EndpointCount(string Endpoint, int Calls);

    /// <summary>
    /// <paramref name="Outcome"/> is hit, miss (this request started the download), shared (it waited
    /// for one already under way), failed or backoff. <paramref name="Queued"/> is the download's wait
    /// for a free download slot, <paramref name="Fetched"/> its time fetching from VRChat's file host
    /// and storing the file.
    /// </summary>
    public sealed record ImageTiming(string Outcome, TimeSpan Queued, TimeSpan Fetched);

    public sealed record Snapshot(
        TimeSpan Pace,
        TimeSpan SyncLock,
        TimeSpan Vrchat, int VrchatCalls, IReadOnlyList<EndpointCount> VrchatEndpoints,
        TimeSpan Db, int DbCommands,
        TimeSpan Redis, int RedisCommands,
        ImageTiming? Image = null);

    /// <summary>A started stopwatch reading, for callers timing a span with no allocation.</summary>
    public static long Now() => Stopwatch.GetTimestamp();

    public static TimeSpan Since(long started) => Stopwatch.GetElapsedTime(started);

    private static string VrchatPath(Uri? uri)
    {
        if (uri is null) return "";
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?')[0];
        // The API's own prefix says nothing; what follows it names the endpoint.
        var api = path.IndexOf("/api/1/", StringComparison.Ordinal);
        return api >= 0 ? path[(api + "/api/1/".Length)..] : path.TrimStart('/');
    }

    // A VRChat id ("usr_...", "wrld_...:123~region(eu)"), a number, or an old-style id such as a
    // ten-character user id with digits in it. Endpoint names are plain words.
    private static readonly Regex IdSegment = new(@"^(?:[a-z]+_.+|.*[:~(].*|\d+|(?=.*\d)[A-Za-z0-9-]{8,})$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The path with its ids taken out ("users/{id}/mutuals"), so the endpoints a request hit can be
    /// logged and counted without naming whom it was about.
    /// </summary>
    public static string TemplatePath(string path) =>
        string.Join('/', path.Split('/').Select(segment => IdSegment.IsMatch(Uri.UnescapeDataString(segment)) ? "{id}" : segment));
}
