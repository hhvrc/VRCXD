using System.Text.Json.Nodes;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The original's InviteGroupDialog: one group invite per chosen user.
public sealed class GroupInviteTests
{
    // A group invitation does not require the recipient to be a friend.
    [Test, Regressions.Issue(737)]
    public async Task Issue_737_a_group_invite_posts_the_user_to_the_groups_invites()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("POST", "groups/grp_invite/invites", """{"success":{"message":"OK","status_code":200}}""");
        await app.LoginAsync();

        var response = await app.Api.PostAsync(app.AccountPath("groups/grp_invite/invites/usr_guest"), null);

        await Assert.That(response.IsSuccessStatusCode).IsTrue();
        var sent = JsonNode.Parse(app.Vrchat.Bodies["POST groups/grp_invite/invites"])!;
        await Assert.That((string?)sent["userId"]).IsEqualTo("usr_guest");
    }
}
