using System.Net;
using System.Text;
using VRCX.Common.Profiling;
using VRCX.Vrchat;

namespace VRCX.Common.Tests;

// What one API request's timings take in: the pace VRChat calls wait on, the calls themselves and
// the endpoints without ids, and nothing from work outside a request or after it finished.
public class RequestTimingsTests
{
    private static readonly Uri Api = new("https://api.vrchat.cloud/api/1/");

    [Test]
    [Arguments("users/usr_0a1b2c3d-1111-2222-3333-444455556666/mutuals", "users/{id}/mutuals")]
    [Arguments("instances/wrld_x:123~region(eu)", "instances/{id}")]
    [Arguments("auth/user/friends", "auth/user/friends")]
    [Arguments("file/file_abc/2/file", "file/{id}/{id}/file")]
    [Arguments("users/8JoV9XEdpo/friendStatus", "users/{id}/friendStatus")]
    [Arguments("user/usr_a/friendRequest", "user/{id}/friendRequest")]
    [Arguments("/1/accounts/usr_me/users/usr_bob", "/{id}/accounts/{id}/users/{id}")]
    public async Task Ids_are_taken_out_of_a_path(string path, string template)
    {
        await Assert.That(RequestTimings.TemplatePath(path)).IsEqualTo(template);
    }

    [Test]
    public async Task Nothing_is_current_outside_a_request()
    {
        await Task.Run(async () =>
        {
            await Assert.That(RequestTimings.Current).IsNull();
            var backend = new Backend(_ => Ok());
            using var client = VrchatApiClient.Create(inner: backend, rates: VrchatRatePolicy.None);
            await client.GetUserAsync("usr_a");
            await Assert.That(backend.Calls).IsEqualTo(1);
        });
    }

    [Test]
    public async Task A_request_counts_its_vrchat_calls_and_their_endpoints()
    {
        var snapshot = await Task.Run(async () =>
        {
            var timings = RequestTimings.Start();
            var backend = new Backend(_ => { Thread.Sleep(20); return Ok(); });
            using var client = VrchatApiClient.Create(inner: backend, rates: VrchatRatePolicy.None);
            await client.GetUserAsync("usr_a");
            await client.GetUserAsync("usr_b");
            await client.GetFriendStatusAsync("usr_a");
            return timings.Finish();
        });

        await Assert.That(snapshot.VrchatCalls).IsEqualTo(3);
        await Assert.That(snapshot.Vrchat).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50));
        await Assert.That(snapshot.VrchatEndpoints).IsEquivalentTo(new[]
        {
            new RequestTimings.EndpointCount("GET users/{id}", 2),
            new RequestTimings.EndpointCount("GET user/{id}/friendStatus", 1),
        });
    }

    // The first response can take much of a short rate window on a cold runner.
    // Advance the limiter clock only for a requested delay. Keep the real timer
    // so RequestTimings still has to attribute the elapsed time to the wait.
    private sealed class PaceClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _now += dueTime;
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    public async Task Waiting_on_the_pace_is_counted_as_pace_and_not_as_vrchat()
    {
        var rule = new VrchatRateRule("users", new System.Text.RegularExpressions.Regex("/users/"), new VrchatRateLimiter([new(1, TimeSpan.FromMilliseconds(200))], new PaceClock()), 0, TimeSpan.Zero);
        var snapshot = await Task.Run(async () =>
        {
            var timings = RequestTimings.Start();
            var backend = new Backend(_ => Ok());
            using var client = VrchatApiClient.Create(inner: backend, rates: new VrchatRatePolicy([rule]));
            await client.GetUserAsync("usr_a");
            await client.GetUserAsync("usr_b");
            return timings.Finish();
        });

        await Assert.That(snapshot.Pace).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(150));
        await Assert.That(snapshot.Vrchat).IsLessThan(TimeSpan.FromMilliseconds(150));
        await Assert.That(snapshot.VrchatCalls).IsEqualTo(2);
    }

    [Test]
    public async Task A_429_back_off_is_pace_and_each_attempt_a_call()
    {
        var rule = new VrchatRateRule("users", new System.Text.RegularExpressions.Regex("/users/"), new VrchatRateLimiter([]), MaxRetries: 1, RetryBaseDelay: TimeSpan.FromMilliseconds(100));
        var first = true;
        var snapshot = await Task.Run(async () =>
        {
            var timings = RequestTimings.Start();
            var backend = new Backend(_ =>
            {
                if (!first) return Ok();
                first = false;
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            });
            using var client = VrchatApiClient.Create(inner: backend, rates: new VrchatRatePolicy([rule]));
            await client.GetUserAsync("usr_a");
            return timings.Finish();
        });

        await Assert.That(snapshot.Pace).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90));
        await Assert.That(snapshot.VrchatCalls).IsEqualTo(2);
    }

    // A request that starts a sync and answers before it ends: the sync carries the request's
    // context, and must not keep adding to a request that is over.
    [Test]
    public async Task Work_a_request_left_running_adds_nothing_once_it_finished()
    {
        var release = new TaskCompletionSource();
        Task leftRunning = Task.CompletedTask;
        var (atFinish, timings) = await Task.Run(() =>
        {
            var timings = RequestTimings.Start();
            leftRunning = Task.Run(async () =>
            {
                await release.Task;
                RequestTimings.Current?.AddDbCommand(TimeSpan.FromSeconds(1));
                timings.AddVrchatCall("GET", new Uri(Api, "users/usr_a"), TimeSpan.FromSeconds(1));
            });
            return Task.FromResult((timings.Finish(), timings));
        });
        release.SetResult();
        await leftRunning;

        var after = timings.Read();
        await Assert.That((after.VrchatCalls, after.Vrchat, after.DbCommands, after.Db)).IsEqualTo((0, TimeSpan.Zero, 0, TimeSpan.Zero));
        await Assert.That(atFinish.DbCommands).IsEqualTo(0);
    }

    // Work a request kicked off (a login's sync) adds VRChat calls while the response starts and
    // reads them; Read counts the endpoints and then copies them, so one added in between
    // overruns the copy. Seen as an IndexOutOfRangeException from RequestTimingMiddleware's
    // OnStarting in QueryCountTests and SocialAggregatesTests under load.
    [Test]
    public async Task Reading_while_calls_are_added_does_not_throw()
    {
        var timings = new RequestTimings();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var adding = Task.Run(() =>
        {
            // Endpoint names are words, so each of these is a new entry.
            for (var i = 0; !stop.IsCancellationRequested; i++)
                timings.AddVrchatCall("GET", new Uri("https://api.vrchat.cloud/api/1/" + Word(i)), TimeSpan.FromMilliseconds(1));
        });
        while (!stop.IsCancellationRequested) timings.Read();
        await adding;

        static string Word(int n)
        {
            var word = new StringBuilder();
            for (; n > 0; n /= 26) word.Append((char)('a' + n % 26));
            return word.Append('x').ToString();
        }
    }

    [Test]
    public async Task The_header_names_every_phase_with_its_counts()
    {
        var snapshot = new RequestTimings.Snapshot(
            TimeSpan.FromMilliseconds(1500), TimeSpan.Zero,
            TimeSpan.FromMilliseconds(312.44), 2, [],
            TimeSpan.FromMilliseconds(4.06), 1,
            TimeSpan.Zero, 0);

        var header = RequestTimingMiddleware.Header(snapshot, TimeSpan.FromMilliseconds(1830.26));

        await Assert.That(header).IsEqualTo("pace;dur=1500, lock;dur=0, vrchat;dur=312.4;desc=\"2 calls\", db;dur=4.1;desc=\"1 query\", redis;dur=0;desc=\"0 commands\", total;dur=1830.3");
    }

    [Test]
    public async Task The_image_proxy_adds_its_queue_and_fetch_to_the_header()
    {
        var snapshot = new RequestTimings.Snapshot(
            TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0, [], TimeSpan.FromMilliseconds(2), 1, TimeSpan.Zero, 0,
            new RequestTimings.ImageTiming("miss", TimeSpan.FromMilliseconds(18000), TimeSpan.FromMilliseconds(640.04)));

        var header = RequestTimingMiddleware.Header(snapshot, TimeSpan.FromMilliseconds(18650));

        await Assert.That(header).IsEqualTo("pace;dur=0, lock;dur=0, vrchat;dur=0;desc=\"0 calls\", db;dur=2;desc=\"1 query\", redis;dur=0;desc=\"0 commands\", image-queue;dur=18000, image;dur=640;desc=\"miss\", total;dur=18650");
    }

    private static HttpResponseMessage Ok() =>
        new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"usr_a","displayName":"A"}""", Encoding.UTF8, "application/json") };

    private sealed class Backend(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(answer(request));
        }
    }
}
