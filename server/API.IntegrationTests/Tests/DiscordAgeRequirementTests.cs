using VRCX.API.IntegrationTests.Regressions;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.API.IntegrationTests.Tests;

// The 18+ requirement on Discord beside the instance's own details. DiscordPresenceTests has it
// with those details turned off (#480).
public sealed class DiscordAgeRequirementTests
{
    private const string World = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b";
    private const string Open = World + ":12345~friends(usr_me)~region(eu)";
    private const string Invite = World + ":12345~private(usr_me)~region(eu)~ageGate";

    private static PresenceInput Input(string location) => new(
        VrchatLocation.Parse(location), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), "The Black Cat", "https://img/thumb.png",
        40, true, null, 3, false, "active", null, null, 0);

    // Friends could not tell from Discord that joining needs an age verified account.
    [Test, Issue(1995)]
    public async Task Issue_1995_an_instances_18_plus_requirement_is_shown_only_when_asked_for_and_never_for_a_hidden_one()
    {
        var now = DateTimeOffset.UtcNow;
        var off = new AccountSettings { DiscordActive = true };
        var on = off with { DiscordShowAgeGate = true };

        await Assert.That(DiscordPresenceService.Build(Input(Open + "~ageGate"), off, now).State).IsEqualTo("Friends #12345 (VR)");
        await Assert.That(DiscordPresenceService.Build(Input(Open + "~ageGate"), on, now).State).IsEqualTo("18+ Friends #12345 (VR)");
        await Assert.That(DiscordPresenceService.Build(Input(Open), on, now).State).IsEqualTo("Friends #12345 (VR)");

        var hidden = DiscordPresenceService.Build(Input(Invite), on with { DiscordHideInvite = true }, now);
        await Assert.That((hidden.Details, hidden.State)).IsEqualTo(("Private World", ""));
    }
}
