using System.Text.RegularExpressions;

namespace VRCX.Vrchat;

/// <summary>
/// A sliding window over real timestamps, as the original's <c>createRateLimiter</c> in
/// <c>src/shared/utils/throttle.js</c>: at most so many requests in any span of the interval.
/// Which requests wait on one is <see cref="VrchatRatePolicy"/>'s to say.
/// </summary>
public sealed class VrchatRateLimiter
{
    /// <summary>At most <paramref name="Limit"/> requests in any <paramref name="Interval"/>-long span.</summary>
    public sealed record Window(int Limit, TimeSpan Interval)
    {
        public int Limit { get; } = Limit > 0 ? Limit : throw new ArgumentOutOfRangeException(nameof(Limit));
        public TimeSpan Interval { get; } = Interval > TimeSpan.Zero ? Interval : throw new ArgumentOutOfRangeException(nameof(Interval));
    }

    private readonly Window[] _windows;
    private readonly TimeSpan _longest;
    private readonly TimeProvider _time;
    // Waiters queue up here in arrival order; whoever holds it is the only one consulting the stamps.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _stamps = new();

    public VrchatRateLimiter(IReadOnlyList<Window> windows, TimeProvider? time = null)
    {
        _windows = windows.ToArray();
        _longest = _windows.Length == 0 ? TimeSpan.Zero : _windows.Max(w => w.Interval);
        _time = time ?? TimeProvider.System;
    }

    public IReadOnlyList<Window> Windows => _windows;

    private readonly Lock _heldLock = new();
    private DateTimeOffset _heldUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// VRChat refused one of these requests with a 429: none of them goes out for
    /// <paramref name="backoff"/> (longer if an earlier hold outlasts it). The original backs off
    /// only the refused request, on one PC with one account; here every account's pages queue on
    /// this limiter, and the ones behind would be refused the same way.
    /// </summary>
    public void Hold(TimeSpan backoff)
    {
        if (backoff <= TimeSpan.Zero) return;
        var until = _time.GetUtcNow() + backoff;
        lock (_heldLock)
        {
            if (until > _heldUntil) _heldUntil = until;
        }
    }

    private TimeSpan HeldFor(DateTimeOffset now)
    {
        lock (_heldLock) return _heldUntil - now;
    }

    /// <summary>Returns once a request may go out, having taken one slot from every window.</summary>
    public async Task AcquireAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                var now = _time.GetUtcNow();
                var wait = NextSlotDelay(now);
                if (HeldFor(now) is var held && held > wait) wait = held;
                if (wait <= TimeSpan.Zero)
                {
                    if (_windows.Length > 0) _stamps.Enqueue(now);
                    return;
                }
                await Task.Delay(wait, _time, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Caller holds _gate.
    private TimeSpan NextSlotDelay(DateTimeOffset now)
    {
        if (_windows.Length == 0) return TimeSpan.Zero;
        while (_stamps.Count > 0 && now - _stamps.Peek() >= _longest) _stamps.Dequeue();

        var wait = TimeSpan.Zero;
        foreach (var window in _windows)
        {
            // Stamps are in arrival order, so the ones inside this window are the tail of the queue.
            var inWindow = 0;
            DateTimeOffset oldestInWindow = default;
            foreach (var stamp in _stamps)
            {
                if (now - stamp >= window.Interval) continue;
                if (inWindow == 0) oldestInWindow = stamp;
                inWindow++;
            }
            if (inWindow < window.Limit) continue;
            var untilFree = oldestInWindow + window.Interval - now;
            if (untilFree > wait) wait = untilFree;
        }
        return wait;
    }
}

/// <summary>
/// One of the original's paced requests: which paths it covers, the pace, and how a 429 on one is
/// retried (the original's <c>executeWithBackoff</c>: the base delay, doubled on every retry).
/// </summary>
public sealed record VrchatRateRule(string Name, Regex Path, VrchatRateLimiter Limiter, int MaxRetries, TimeSpan RetryBaseDelay)
{
    public bool Matches(Uri? uri) => uri is not null && Path.IsMatch(uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?')[0]);
}

/// <summary>Where the end of VRChat's Retry-After pause is kept across a restart. Both calls must not throw and not block for long.</summary>
public interface IRetryAfterStore
{
    DateTimeOffset? Load();
    void Save(DateTimeOffset until);
}

/// <summary>
/// Which requests to VRChat are paced or retried. The server holds itself to exactly what the
/// original VRCX does, no more and no less: the original paces two bulk reads, retries those and
/// mark-as-seen on a 429, and sends everything else as it comes, answering a 429 as the error it is.
///
/// - The friend list's pages: 60 a minute, a 429 retried five times from one second
///   (<c>bulkRefreshFriends</c> in <c>src/stores/friend.js</c>).
/// - A user's mutual friends' pages: 5 a second, a 429 retried four times from half a second
///   (<c>fetchMutualGraph</c> and <c>fetchMutualFriendsForUser</c> in <c>src/stores/charts.js</c>).
/// - Marking a notification seen: no pace, a 429 retried three times from one second
///   (<c>processSeeQueue</c> in <c>src/stores/notification/index.js</c>).
///
/// The original builds a limiter per run on one PC with one account. Here each pace is one for the
/// whole process, since VRChat counts per source IP and every account on this server shares one.
///
/// Two things go beyond the original, both because VRChat refuses by IP and every account here
/// shares one. When VRChat answers 429 with a Retry-After, nothing is sent from this server until
/// that time has passed, and the refused request is then sent again. And while a refused paced
/// request backs off, the other requests under the same pace wait with it
/// (<see cref="VrchatRateLimiter.Hold"/>): they would be refused the same way.
/// </summary>
public sealed class VrchatRatePolicy(IReadOnlyList<VrchatRateRule> rules, TimeProvider? time = null, IRetryAfterStore? store = null)
{
    /// <summary>How often a request VRChat refused with a Retry-After is sent again once it has passed.</summary>
    public const int RetryAfterRetries = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _blockedLock = new();
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private IRetryAfterStore? _store = store;

    /// <summary>
    /// Keeps the pause VRChat asked for where a restart finds it, and takes up one a previous run left. The
    /// original holds its pause for as long as its process lives; this only keeps that pause across a
    /// restart of ours, so a crash loop does not ask VRChat again at once. It adds no pace and no request.
    /// </summary>
    public void UseStore(IRetryAfterStore store)
    {
        _store = store;
        if (store.Load() is { } until && until > _time.GetUtcNow())
        {
            lock (_blockedLock)
            {
                if (until > _blockedUntil) _blockedUntil = until;
            }
        }
    }

    /// <summary>When the pause now running ends; in the past (or <see cref="DateTimeOffset.MinValue"/>) when none runs.</summary>
    public DateTimeOffset PausedUntil
    {
        get { lock (_blockedLock) return _blockedUntil; }
    }

    /// <summary>VRChat asked for a pause: nothing goes out for <paramref name="retryAfter"/> (longer if an earlier pause outlasts it).</summary>
    public void Pause(TimeSpan retryAfter)
    {
        if (retryAfter <= TimeSpan.Zero) return;
        var until = _time.GetUtcNow() + retryAfter;
        var extended = false;
        lock (_blockedLock)
        {
            if (until > _blockedUntil)
            {
                _blockedUntil = until;
                extended = true;
            }
        }
        if (extended) _store?.Save(until);
    }

    /// <summary>Returns once no pause VRChat asked for is running.</summary>
    public async Task WaitForPauseAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_blockedLock) wait = _blockedUntil - _time.GetUtcNow();
            if (wait <= TimeSpan.Zero) return;
            await Task.Delay(wait, _time, ct);
        }
    }

    /// <summary>The original's pacing; what every production client uses.</summary>
    public static VrchatRatePolicy Upstream { get; } = new(
    [
        new VrchatRateRule("friends", new Regex("/auth/user/friends$", RegexOptions.CultureInvariant),
            new VrchatRateLimiter([new(60, TimeSpan.FromMinutes(1))]), MaxRetries: 5, RetryBaseDelay: TimeSpan.FromSeconds(1)),
        new VrchatRateRule("mutual friends", new Regex("/users/[^/]+/mutuals/friends$", RegexOptions.CultureInvariant),
            new VrchatRateLimiter([new(5, TimeSpan.FromSeconds(1))]), MaxRetries: 4, RetryBaseDelay: TimeSpan.FromMilliseconds(500)),
        new VrchatRateRule("mark as seen", new Regex("/notifications/[^/]+/see$", RegexOptions.CultureInvariant),
            new VrchatRateLimiter([]), MaxRetries: 3, RetryBaseDelay: TimeSpan.FromSeconds(1)),
    ]);

    /// <summary>No pacing and no retries. For tests against a fake VRChat.</summary>
    public static VrchatRatePolicy None { get; } = new([]);

    public IReadOnlyList<VrchatRateRule> Rules => rules;

    /// <summary>The rule a request falls under, or null for one that goes out as it comes.</summary>
    public VrchatRateRule? For(Uri? uri)
    {
        foreach (var rule in rules)
            if (rule.Matches(uri)) return rule;
        return null;
    }
}
