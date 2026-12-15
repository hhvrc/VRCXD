using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VRCX.Vrchat;

namespace VRCX.Common.Tests;

// How the server paces what it sends to VRChat: exactly the original's two paced reads and its retried writes, a 429
// handled as the original does, and VRChat's own Retry-After honoured for every client.
public class VrchatRateLimiterTests
{
    private static readonly Uri Api = new("https://api.vrchat.cloud/api/1/");

    [Test]
    public async Task The_policy_paces_what_the_original_paces_and_nothing_else()
    {
        var policy = VrchatRatePolicy.Upstream;

        // bulkRefreshFriends in src/stores/friend.js: 60 a minute, five retries from one second.
        var friends = policy.For(new Uri(Api, "auth/user/friends?offline=false&n=100&offset=0"))!;
        await Assert.That(friends.Limiter.Windows.Select(w => (w.Limit, w.Interval))).IsEquivalentTo([(60, TimeSpan.FromMinutes(1))]);
        await Assert.That((friends.MaxRetries, friends.RetryBaseDelay)).IsEqualTo((5, TimeSpan.FromSeconds(1)));

        // fetchMutualGraph and fetchMutualFriendsForUser in src/stores/charts.js: 5 a second, four retries from half a second.
        var mutuals = policy.For(new Uri(Api, "users/usr_a/mutuals/friends?n=100&offset=0"))!;
        await Assert.That(mutuals.Limiter.Windows.Select(w => (w.Limit, w.Interval))).IsEquivalentTo([(5, TimeSpan.FromSeconds(1))]);
        await Assert.That((mutuals.MaxRetries, mutuals.RetryBaseDelay)).IsEqualTo((4, TimeSpan.FromMilliseconds(500)));

        // processSeeQueue in src/stores/notification/index.js: no pace, three retries from one second.
        foreach (var path in new[] { "auth/user/notifications/not_a/see", "notifications/not_a/see" })
        {
            var see = policy.For(new Uri(Api, path))!;
            await Assert.That(see.Limiter.Windows).IsEmpty();
            await Assert.That((see.MaxRetries, see.RetryBaseDelay)).IsEqualTo((3, TimeSpan.FromSeconds(1)));
        }

        foreach (var path in new[] { "notifications/not_a/hide", "notifications/not_a/respond", "auth/user", "users/usr_a", "users/usr_a/mutuals", "users/usr_a/friendStatus", "worlds/wrld_a", "instances/wrld_a:1", "file/file_a/1/file", "auth/user/friends/usr_a" })
            await Assert.That(policy.For(new Uri(Api, path))).IsNull();
        await Assert.That(VrchatRatePolicy.None.Rules.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Sliding_window_lets_the_burst_through_and_delays_the_next()
    {
        var limiter = new VrchatRateLimiter([new(3, TimeSpan.FromMilliseconds(300))]);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < 3; i++) await limiter.AcquireAsync();
        var burst = clock.Elapsed;
        await limiter.AcquireAsync();
        var fourth = clock.Elapsed;

        await Assert.That(burst).IsLessThan(TimeSpan.FromMilliseconds(150));
        await Assert.That(fourth).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
    }

    // The freeze this replaced: a profile, an instance and the inventory waiting a minute behind a
    // sync, because every request shared the friend list's 60 a minute.
    [Test]
    public async Task Requests_the_original_does_not_pace_go_out_as_they_come()
    {
        var backend = new ScriptedBackend(() => Ok());
        using var client = VrchatApiClient.Create(inner: backend, rates: VrchatRatePolicy.Upstream);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => client.GetUserAsync($"usr_{i}")));

        await Assert.That(backend.Calls).IsEqualTo(200);
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task A_paced_request_waits_for_its_pace()
    {
        var rule = new VrchatRateRule("users", new System.Text.RegularExpressions.Regex("/users/"), new VrchatRateLimiter([new(2, TimeSpan.FromMilliseconds(300))]), 0, TimeSpan.Zero);
        var backend = new ScriptedBackend(() => Ok());
        using var client = VrchatApiClient.Create(inner: backend, rates: new VrchatRatePolicy([rule]));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < 3; i++) await client.GetUserAsync($"usr_{i}");

        await Assert.That(clock.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
    }

    // Opening the notification center with many unread group notifications ran into VRChat's rate
    // limit, and the ones refused stayed unread. A refused mark-as-seen is tried again after a wait.
    [Test, Issue(1656)]
    public async Task Issue_1656_a_mark_as_seen_vrchat_rate_limits_is_tried_again()
    {
        var refused = false;
        var backend = new ScriptedBackend(() =>
        {
            if (refused) return Ok();
            refused = true;
            return TooManyRequests(null);
        });
        using var client = VrchatApiClient.Create(inner: backend, rates: VrchatRatePolicy.Upstream);

        await client.SeeNotificationV2Async("not_a");

        await Assert.That(backend.Calls).IsEqualTo(2);
    }

    // The original's request layer throws a 429 like any other status; only what a rule names is retried.
    [Test]
    public async Task A_429_on_an_unpaced_request_is_handed_back_at_once()
    {
        var backend = new ScriptedBackend(() => TooManyRequests(null));
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, VrchatRatePolicy.None));

        using var response = await http.GetAsync(new Uri(Api, "users/usr_a"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(backend.Calls).IsEqualTo(1);
    }

    // The original's executeWithBackoff: retry with a doubling delay, then hand back the 429.
    [Test]
    public async Task A_429_on_a_paced_request_is_retried_with_backoff_and_then_handed_back()
    {
        var rule = new VrchatRateRule("users", new System.Text.RegularExpressions.Regex("/users/"), new VrchatRateLimiter([]), MaxRetries: 2, RetryBaseDelay: TimeSpan.FromMilliseconds(100));
        var backend = new ScriptedBackend(() => TooManyRequests(null));
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, new VrchatRatePolicy([rule])));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var response = await http.GetAsync(new Uri(Api, "users/usr_a"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(backend.Calls).IsEqualTo(3);
        // 100 ms, then 200 ms.
        await Assert.That(clock.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(280));
    }

    // Beyond the original, whose limiter is one PC's: the pages of other accounts queued behind a
    // refused one would be refused too, so they wait out its backoff.
    [Test]
    public async Task A_429_on_a_paced_request_holds_the_rules_other_requests_for_the_backoff()
    {
        var rule = new VrchatRateRule("users", new System.Text.RegularExpressions.Regex("/users/"), new VrchatRateLimiter([]), MaxRetries: 1, RetryBaseDelay: TimeSpan.FromMilliseconds(400));
        var first = true;
        var arrivals = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var backend = new ScriptedBackend(() =>
        {
            arrivals.Enqueue(clock.Elapsed);
            if (!first) return Ok();
            first = false;
            return TooManyRequests(null);
        });
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, new VrchatRatePolicy([rule])));

        var refused = http.GetAsync(new Uri(Api, "users/usr_a"));
        await Task.Delay(100);
        using var other = await http.GetAsync(new Uri(Api, "users/usr_b"));
        using var retried = await refused;

        await Assert.That((other.StatusCode, retried.StatusCode)).IsEqualTo((HttpStatusCode.OK, HttpStatusCode.OK));
        // Nothing reached VRChat between the refusal and the end of its backoff.
        await Assert.That(arrivals.Skip(1).Min()).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(380));
    }

    [Test]
    public async Task A_retry_after_pauses_every_client_sharing_the_policy_and_the_request_is_sent_again()
    {
        var policy = new VrchatRatePolicy([]);
        var backend = new CountingBackend(firstResponse: TooManyRequests(TimeSpan.FromMilliseconds(400)));
        using var a = VrchatApiClient.Create(inner: backend, rates: policy);
        using var b = VrchatApiClient.Create(inner: backend, rates: policy);
        // a gets the 429 and is sent again after Retry-After; b, sent right after, must not jump the pause.
        var first = a.GetUserAsync("usr_a");
        await Task.Delay(20);
        var second = b.GetUserAsync("usr_b");
        await Task.WhenAll(first, second);

        await Assert.That(backend.Calls).IsEqualTo(3);
        await Assert.That(backend.SentAt[1] - backend.SentAt[0]).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(350));
        await Assert.That(backend.SentAt[2] - backend.SentAt[0]).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(350));
    }

    // A restart loop forgot the pause and asked VRChat again at once. The pause is kept where a restart finds
    // it; it is the same pause the original holds for its process lifetime, not a new one.
    [Test]
    public async Task A_retry_after_pause_is_kept_and_taken_up_by_the_next_run()
    {
        var store = new MemoryStore();
        var first = new VrchatRatePolicy([], store: store);
        first.Pause(TimeSpan.FromMilliseconds(400));
        await Assert.That(store.Saved.Count).IsEqualTo(1);

        // The next run: a fresh policy, which sends nothing until the kept pause has passed.
        var second = new VrchatRatePolicy([]);
        second.UseStore(store);
        var backend = new ScriptedBackend(Ok);
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, second));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var response = await http.GetAsync(new Uri(Api, "users/usr_a"));

        await Assert.That(clock.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300));
        await Assert.That(backend.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task A_pause_that_is_over_or_shorter_than_the_running_one_is_not_kept_again_and_a_stale_one_is_ignored()
    {
        var store = new MemoryStore { Stored = DateTimeOffset.UtcNow.AddMinutes(-5) };
        var policy = new VrchatRatePolicy([]);
        policy.UseStore(store);
        await Assert.That(policy.PausedUntil).IsLessThan(DateTimeOffset.UtcNow);

        policy.Pause(TimeSpan.FromMinutes(10));
        policy.Pause(TimeSpan.FromMinutes(1));
        policy.Pause(TimeSpan.Zero);

        await Assert.That(store.Saved.Count).IsEqualTo(1);
        await Assert.That(policy.PausedUntil).IsEqualTo(store.Saved[0]);
        // A later run that finds a longer pause kept holds to it.
        var next = new VrchatRatePolicy([]);
        next.UseStore(store);
        await Assert.That(next.PausedUntil).IsEqualTo(store.Saved[0]);
    }

    [Test]
    public async Task A_policy_without_a_store_pauses_as_before()
    {
        var policy = new VrchatRatePolicy([]);

        policy.Pause(TimeSpan.FromMinutes(1));

        await Assert.That(policy.PausedUntil).IsGreaterThan(DateTimeOffset.UtcNow.AddSeconds(30));
    }

    private sealed class MemoryStore : IRetryAfterStore
    {
        public DateTimeOffset? Stored { get; set; }
        public List<DateTimeOffset> Saved { get; } = [];
        public DateTimeOffset? Load() => Stored;

        public void Save(DateTimeOffset until)
        {
            Saved.Add(until);
            Stored = until;
        }
    }

    [Test]
    public async Task A_request_refused_with_a_retry_after_every_time_is_handed_back_in_the_end()
    {
        var backend = new ScriptedBackend(() => TooManyRequests(TimeSpan.Zero));
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, new VrchatRatePolicy([])));

        using var response = await http.GetAsync(new Uri(Api, "users/usr_a"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(backend.Calls).IsEqualTo(1 + VrchatRatePolicy.RetryAfterRetries);
    }

    [Test]
    public async Task Other_errors_are_not_retried()
    {
        var backend = new ScriptedBackend(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var http = new HttpClient(new VrchatThrottlingHandler(backend, VrchatRatePolicy.Upstream));

        using var response = await http.GetAsync(new Uri(Api, "auth/user/friends"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(backend.Calls).IsEqualTo(1);
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"id":"usr_x","displayName":"x"}""", Encoding.UTF8, "application/json"),
    };

    private sealed class ScriptedBackend(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(answer());
        }
    }

    private static HttpResponseMessage TooManyRequests(TimeSpan? retryAfter) =>
        new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = retryAfter is { } delay ? new RetryConditionHeaderValue(delay) : null },
            Content = new StringContent("""{"error":{"message":"Too Many Requests","status_code":429}}""", Encoding.UTF8, "application/json"),
        };

    /// <summary>Answers the first request as told and every later one with an empty user; records when each arrived.</summary>
    private sealed class CountingBackend(HttpResponseMessage firstResponse) : HttpMessageHandler
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private HttpResponseMessage? _first = firstResponse;
        public int Calls { get; private set; }
        public List<TimeSpan> SentAt { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (SentAt)
            {
                Calls++;
                SentAt.Add(_clock.Elapsed);
                var first = _first;
                _first = null;
                return Task.FromResult(first ?? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"usr_x","displayName":"x"}""", Encoding.UTF8, "application/json"),
                });
            }
        }
    }
}
