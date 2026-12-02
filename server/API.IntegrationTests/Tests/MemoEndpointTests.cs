using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The memo endpoints answer through Common/Features/Memos, with one rule for every kind: an empty
// memo removes it, and a memo that is not there reads as empty. These pin the parts no other test
// asks for.
public sealed class MemoEndpointTests
{
    private static async Task<string> ProblemTypeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString()!;

    // A memo that is not there has no time; the response leaves out what is null.
    private static DateTimeOffset? UpdatedAt(JsonElement memo) =>
        memo.TryGetProperty("updatedAt", out var at) && at.ValueKind != JsonValueKind.Null ? at.GetDateTimeOffset() : null;

    [Test]
    public async Task A_user_memo_is_written_read_and_removed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        await app.LoginAsync();

        var none = await app.GetJsonAsync($"/1/users/{bob.Id}/memo");
        await Assert.That(none.GetProperty("memo").GetString()).IsEqualTo("");
        await Assert.That(UpdatedAt(none)).IsNull();

        var written = await app.Api.PutAsJsonAsync($"/1/users/{bob.Id}/memo", new { memo = "Bobby" });
        await Assert.That(written.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var read = await app.GetJsonAsync($"/1/users/{bob.Id}/memo");
        await Assert.That(read.GetProperty("userId").GetString()).IsEqualTo(bob.Id);
        await Assert.That(read.GetProperty("memo").GetString()).IsEqualTo("Bobby");
        await Assert.That(read.GetProperty("updatedAt").GetDateTimeOffset()).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));

        // Removing is fine twice: the second time there is none.
        for (var i = 0; i < 2; i++)
            await Assert.That((await app.Api.DeleteAsync($"/1/users/{bob.Id}/memo")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await app.GetJsonAsync($"/1/users/{bob.Id}/memo")).GetProperty("memo").GetString()).IsEqualTo("");
    }

    // Writing an empty memo removed a world's or an avatar's memo but stored an empty one on a
    // user, which then read as a memo. Now it removes every kind, seen or not.
    [Test]
    public async Task An_empty_memo_removes_it_on_every_kind()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.Friend("usr_bob_empty", "Bob");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_memo_empty", Name = "Mirrors", FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        foreach (var path in new[] { $"/1/users/{bob.Id}/memo", "/1/worlds/wrld_memo_empty/memo" })
        {
            await Assert.That((await app.Api.PutAsJsonAsync(path, new { memo = "kept" })).StatusCode).IsEqualTo(HttpStatusCode.OK);
            var removed = await app.Api.PutAsJsonAsync(path, new { memo = "  " });
            await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var body = await removed.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(body.GetProperty("memo").GetString()).IsEqualTo("");
            await Assert.That(UpdatedAt(body)).IsNull();
            var read = await app.GetJsonAsync(path);
            await Assert.That((read.GetProperty("memo").GetString(), UpdatedAt(read))).IsEqualTo(("", (DateTimeOffset?)null));
        }

        // Removing what was never seen is not refused either.
        await Assert.That((await app.Api.PutAsJsonAsync("/1/users/usr_nobody/memo", new { memo = "" })).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task A_memo_on_something_never_seen_is_refused_and_reads_empty()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var user = await app.Api.PutAsJsonAsync("/1/users/usr_nobody/memo", new { memo = "x" });
        await Assert.That((user.StatusCode, await ProblemTypeAsync(user))).IsEqualTo((HttpStatusCode.NotFound, "User.NotFound"));
        var world = await app.Api.PutAsJsonAsync("/1/worlds/wrld_nowhere/memo", new { memo = "x" });
        await Assert.That((world.StatusCode, await ProblemTypeAsync(world))).IsEqualTo((HttpStatusCode.NotFound, "World.NotFound"));
        var avatar = await app.Api.PutAsJsonAsync("/1/avatars/avtr_none/memo", new { memo = "x" });
        await Assert.That((avatar.StatusCode, await ProblemTypeAsync(avatar))).IsEqualTo((HttpStatusCode.NotFound, "Avatar.NotFound"));

        await Assert.That((await app.GetJsonAsync("/1/worlds/wrld_nowhere/memo")).GetProperty("memo").GetString()).IsEqualTo("");
        await Assert.That((await app.GetJsonAsync("/1/avatars/avtr_none/memo")).GetProperty("memo").GetString()).IsEqualTo("");
        await Assert.That((await app.GetJsonAsync("/1/users/usr_nobody/memo")).GetProperty("memo").GetString()).IsEqualTo("");
    }
}
