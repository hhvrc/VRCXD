using System.Net;
using System.Net.Http.Json;
using VRCX.Common.Features.Accounts;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class StatusPresetTests
{
    [Test]
    public async Task Concurrent_edits_preserve_other_presets_and_do_not_publish_a_status()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.ClearRequests();
        var path = app.AccountPath("settings/status-presets");
        async Task<PresetChange> Change(string text, bool remove = false)
        {
            using var response = await app.Api.PutAsJsonAsync(path, new { status = "busy", statusDescription = text, remove });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<PresetChange>())!;
        }

        await Assert.That((await app.GetJsonAsync(path)).GetArrayLength()).IsEqualTo(0);
        await Task.WhenAll(Change(""), Change("Lunch"));
        var repeat = await Change("Lunch");
        await Assert.That(repeat.Outcome).IsEqualTo("exists");
        await Assert.That(repeat.Presets.Length).IsEqualTo(2);
        for (var i = 0; i < 8; i++) await Change($"Away {i}");
        await Assert.That((await Change("Extra")).Outcome).IsEqualTo("limit");
        await Change("Lunch", true);
        var saved = await app.Api.GetFromJsonAsync<StatusPreset[]>(path);
        await Assert.That(saved!.Length).IsEqualTo(9);
        await Assert.That(saved!.Any(p => p.StatusDescription == "Lunch")).IsFalse();
        await Assert.That((await app.Api.GetAsync("/1/accounts/usr_missing/settings/status-presets")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await app.Api.PutAsJsonAsync(path, new { status = "busy", statusDescription = new string('x', 33) })).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }
}
