using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// Upstream issue 1396: the original's status bar and login page show status.vrchat.com's incidents.
public sealed class VrchatStatusTests
{
    private static async Task<(VRCX.Testing.VrcxScenario App, FakeVrchatStatus Stub)> StartAsync(string description, string indicator)
    {
        var stub = new FakeVrchatStatus(description, indicator);
        var app = await VRCX.Testing.VrcxScenario.StartAsync(new()
        {
            ConfigureServices = s => s.AddHttpClient(VrchatStatus.ClientName).ConfigurePrimaryHttpMessageHandler(() => stub),
        });
        return (app, stub);
    }

    [Test, Regressions.Issue(1396)]
    public async Task Issue_1396_an_outage_reports_the_description_and_affected_components()
    {
        var (app, stub) = await StartAsync("Major System Outage", "major");
        await using var _ = app;

        var status = await app.GetJsonAsync("/1/vrchat-status");

        await Assert.That(status.GetProperty("status").GetString()).IsEqualTo("Major System Outage");
        await Assert.That(status.GetProperty("indicator").GetString()).IsEqualTo("major");
        await Assert.That(status.GetProperty("summary").GetString()).IsEqualTo("API, Realtime");
        await Assert.That(status.GetProperty("hasIssue").GetBoolean()).IsTrue();

        // Within the 2 minute window the cached answer is served.
        await app.GetJsonAsync("/1/vrchat-status");
        await Assert.That(stub.Calls).IsEqualTo(2);
    }

    [Test, Regressions.Issue(1396)]
    public async Task Issue_1396_all_systems_operational_is_no_issue()
    {
        await using var app = await VRCX.Testing.VrcxScenario.StartAsync();
        var stub = app.Services.GetRequiredService<FakeVrchatStatus>();

        var status = await app.GetJsonAsync("/1/vrchat-status");

        await Assert.That(status.GetProperty("status").GetString()).IsEqualTo("");
        await Assert.That(status.GetProperty("hasIssue").GetBoolean()).IsFalse();
        // The summary is only read when something is wrong.
        await Assert.That(stub.Calls).IsEqualTo(1);
    }
}
