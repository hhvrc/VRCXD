using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The original's groups tab reads its limits from VRChat's config constants.GROUPS.
public sealed class GroupLimitsTests
{
    [Test]
    public async Task Limits_come_from_the_config_with_defaults_for_missing_ones()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Json("config", """{"constants":{"GROUPS":{"MAX_OWNED":7,"MAX_JOINED":120,"MAX_LINKS":5,"MAX_ROLES":60}}}""");
        var limits = await app.GetJsonAsync($"/1/accounts/{app.AccountId}/groups/limits");
        await Assert.That(limits.GetProperty("maxOwned").GetInt32()).IsEqualTo(7);
        await Assert.That(limits.GetProperty("maxJoined").GetInt32()).IsEqualTo(120);
        await Assert.That(limits.GetProperty("maxJoinedPlus").GetInt32()).IsEqualTo(200);
        // Upstream 0eff8ee2: Edit Group's links and languages and the Roles dialog's roles.
        await Assert.That(limits.GetProperty("maxLinks").GetInt32()).IsEqualTo(5);
        await Assert.That(limits.GetProperty("maxLanguages").GetInt32()).IsEqualTo(3);
        await Assert.That(limits.GetProperty("maxRoles").GetInt32()).IsEqualTo(60);
    }
}
