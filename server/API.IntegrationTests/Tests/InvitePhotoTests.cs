using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using VRCX.Testing;
using Microsoft.EntityFrameworkCore;

namespace VRCX.API.IntegrationTests.Tests;

// VRC+ invites with a picture, and invite requests with a saved message, with VRChat faked.
public sealed class InvitePhotoTests
{
    private const string Account = "usr_photo_account";
    private const string Friend = "usr_photo_friend";

    private static async Task<HttpClient> LoginAsync(VrcxScenario app)
    {
        app.Vrchat.Json("auth/user", $$"""{"id":"{{Account}}","displayName":"Photo","username":"photo"}""");
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "photo", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return client;
    }

    private static MultipartFormDataContent Form(params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        var image = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "image", "image.png");
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        return form;
    }

    [Test]
    public async Task An_invite_photo_goes_to_the_photo_endpoint_with_its_data()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json($"invite/{Friend}/photo", "{}");
        using var client = await LoginAsync(app);

        var response = await client.PostAsync($"/1/accounts/{Account}/invites/{Friend}/photo", Form(("location", "wrld_x:1"), ("worldName", "World"), ("messageSlot", "3")));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Calls).Contains($"POST invite/{Friend}/photo");
        await Assert.That(app.Vrchat.Bodies[$"POST invite/{Friend}/photo"]).Contains("\"messageSlot\":3");
    }

    [Test]
    public async Task An_invite_request_can_carry_a_saved_message()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json($"requestInvite/{Friend}", "{}");
        using var client = await LoginAsync(app);

        var withSlot = await client.PostAsJsonAsync($"/1/accounts/{Account}/invite-requests/{Friend}", new { requestSlot = 2 });
        var body = app.Vrchat.Bodies[$"POST requestInvite/{Friend}"];
        var plain = await client.PostAsync($"/1/accounts/{Account}/invite-requests/{Friend}", null);

        await Assert.That(withSlot.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(body).Contains("\"requestSlot\":2");
        await Assert.That(plain.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task An_invite_answer_with_a_photo_also_hides_the_invite()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string notification = "not_photo_answer";
        app.Vrchat
            .Json($"invite/{notification}/response/photo", "{}")
            .Json($"auth/user/notifications/{notification}/hide", "{}");
        using var client = await LoginAsync(app);

        var response = await client.PostAsync($"/1/accounts/{Account}/notifications/{notification}/invite-response/photo", Form(("responseSlot", "1")));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Calls).Contains($"POST invite/{notification}/response/photo");
        await Assert.That(app.Vrchat.Calls).Contains($"PUT auth/user/notifications/{notification}/hide");
    }

    [Test, Arguments(false), Arguments(true)]
    public async Task A_sent_reply_survives_a_failed_hide(bool photo)
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await LoginAsync(app);
        const string id = "not_partial";
        var suffix = photo ? "/photo" : "";
        var send = $"invite/{id}/response{suffix}";
        var hide = $"auth/user/notifications/{id}/hide";
        app.Vrchat.Json(send, "{}").Status(hide, HttpStatusCode.Forbidden, "Denied");
        await using var db = app.CreateDbContext();
        db.Notifications.Add(new() { Id = id, OwnerUserId = Account, Type = "invite", Version = 1, Message = "Invite", CreatedAt = app.Time.GetUtcNow(), FetchedAt = app.Time.GetUtcNow() });
        await db.SaveChangesAsync();

        var path = $"/1/accounts/{Account}/notifications/{id}/invite-response{suffix}";
        var response = photo ? await client.PostAsync(path, Form(("responseSlot", "1"))) : await client.PostAsJsonAsync(path, new { responseSlot = 1 });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("hidden").GetBoolean()).IsFalse();
        await Assert.That(app.Vrchat.CountOf("POST", send)).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("PUT", hide)).IsEqualTo(1);
        await Assert.That(await db.Notifications.Where(n => n.Id == id).Select(n => n.Hidden).SingleAsync()).IsFalse();
    }
}
