using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VRCX.Common.Options;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// "Sometimes really slow": every API response says where its time went (Server-Timing), slow
// requests are logged with the breakdown, and work outside the request never shows up in it.
public sealed class RequestTimingTests
{
    [Test]
    public async Task A_request_that_asks_vrchat_reports_its_calls_and_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_timed", "Timed");
        await app.LoginAsync();
        var before = app.Vrchat.Requests.Count;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/1/users/usr_timed?refresh=true");
        request.Headers.Add("Origin", "https://client.example");
        using var response = await app.Api.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var timing = Parse(response);
        var calls = app.Vrchat.Requests.Count - before;
        app.Vrchat.AssertCalled("GET", "users/usr_timed");
        await Assert.That(timing.Keys).IsEquivalentTo(new[] { "pace", "lock", "vrchat", "db", "redis", "total" });
        await Assert.That(timing["vrchat"].Desc).IsEqualTo(calls == 1 ? "1 call" : $"{calls} calls");
        await Assert.That(Count(timing["db"].Desc)).IsGreaterThan(0);
        await Assert.That(timing["db"].Dur).IsGreaterThan(0);
        await Assert.That(timing["total"].Dur).IsGreaterThanOrEqualTo(timing["vrchat"].Dur + timing["db"].Dur);
        // The web client may be served from another origin and must be able to read it.
        await Assert.That(response.Headers.GetValues("Access-Control-Expose-Headers").SelectMany(v => v.Split(',')).Select(v => v.Trim()))
            .Contains("Server-Timing");
        await Assert.That(response.Headers.GetValues("Timing-Allow-Origin").Single()).IsEqualTo("*");
    }

    [Test]
    public async Task A_sync_running_beside_a_request_does_not_show_up_in_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var inFriends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo = new ManualResetEventSlim();
        app.Vrchat.On("GET", "auth/user/friends", _ =>
        {
            inFriends.TrySetResult();
            letGo.Wait(TimeSpan.FromSeconds(10));
            return FakeVrchatApi.Response(HttpStatusCode.OK, "[]");
        });

        var sync = Task.Run(() => app.Jobs.FullSyncAsync());
        await inFriends.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var response = await app.Api.GetAsync("/1/accounts");
        letGo.Set();
        await sync;

        var timing = Parse(response);
        await Assert.That(timing["vrchat"].Desc).IsEqualTo("0 calls");
        await Assert.That(timing["vrchat"].Dur).IsEqualTo(0);
        await Assert.That(timing["pace"].Dur).IsEqualTo(0);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsGreaterThan(0);
    }

    [Test]
    public async Task A_slow_request_is_logged_with_its_route_and_the_vrchat_endpoints_it_hit()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions
        {
            ConfigureServices = services => services.Replace(ServiceDescriptor.Singleton(new ProfilingOptions { SlowRequestMs = 100 })),
        });
        var slow = app.Vrchat.User("usr_slowpoke", "Slowpoke");
        await app.LoginAsync();
        app.Vrchat.On("GET", "users/usr_slowpoke", _ =>
        {
            Thread.Sleep(200);
            return FakeVrchatApi.Ok(slow.Json);
        });
        // The login before is slow too, under a threshold this low.
        app.Logs.Clear();

        using var response = await app.Api.GetAsync("/1/users/usr_slowpoke?refresh=true");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var logged = app.Logs.Warnings.Where(l => l.Message.StartsWith("Slow request", StringComparison.Ordinal)).ToList();
        await Assert.That(logged.Count).IsEqualTo(1);
        var line = logged[0].Message;
        await Assert.That(line).Contains("GET");
        await Assert.That(line).Contains("users/{");
        await Assert.That(line).Contains("GET users/{id}");
        // The route and endpoints are templates: the log does not say whom the request was about.
        await Assert.That(line).DoesNotContain("usr_slowpoke");
        await Assert.That(Parse(response)["vrchat"].Dur).IsGreaterThanOrEqualTo(150);
    }

    [Test]
    public async Task The_header_can_be_turned_off_and_fast_requests_are_not_logged()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions
        {
            ConfigureServices = services => services.Replace(ServiceDescriptor.Singleton(new ProfilingOptions { ServerTiming = false, SlowRequestMs = 60_000 })),
        });
        await app.LoginAsync();

        using var response = await app.Api.GetAsync("/1/accounts");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.Contains("Server-Timing")).IsFalse();
        await Assert.That(app.Logs.Warnings.Any(l => l.Message.StartsWith("Slow request", StringComparison.Ordinal))).IsFalse();
    }

    private static int Count(string? desc) => int.Parse(desc!.Split(' ')[0], CultureInfo.InvariantCulture);

    private static Dictionary<string, (double Dur, string? Desc)> Parse(HttpResponseMessage response)
    {
        var header = string.Join(", ", response.Headers.GetValues("Server-Timing"));
        var metrics = new Dictionary<string, (double, string?)>();
        foreach (var entry in header.Split(','))
        {
            var parts = entry.Trim().Split(';');
            var dur = parts.Select(p => Regex.Match(p, "^dur=(.+)$")).First(m => m.Success).Groups[1].Value;
            var desc = parts.Select(p => Regex.Match(p, "^desc=\"(.*)\"$")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            metrics[parts[0]] = (double.Parse(dur, CultureInfo.InvariantCulture), desc);
        }
        return metrics;
    }
}
