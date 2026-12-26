using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VRCX.API.IntegrationTests.Regressions;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The account's notes as one list, and copying them into memos. Both use stored data only.
public sealed class UserNotesListTests
{
    private static async Task<JsonElement> CopyAsync(VrcxScenario app, params string[] userIds)
    {
        var response = await app.Api.PostAsJsonAsync($"/1/accounts/{app.AccountId}/user-notes/copy-to-memos", new { userIds });
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<Dictionary<string, string>> MemosAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        return await db.UserMemos.ToDictionaryAsync(m => m.UserId, m => m.Memo);
    }

    [Test, Issue(1988)]
    public async Task Issue_1988_notes_on_friends_and_strangers_are_listed_without_asking_VRChat()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_friend", "Alice");
        app.Vrchat.User("usr_stranger", "Bea");
        app.Vrchat.UserNote("usr_friend", "from work");
        app.Vrchat.UserNote("usr_stranger", "met at the bar");
        await app.LoginAsync();
        await app.Api.PutAsJsonAsync("/1/users/usr_friend/memo", new { memo = "Ally" });
        var before = app.Vrchat.Calls.Count;

        var list = (await app.GetJsonAsync($"/1/accounts/{app.AccountId}/user-notes")).EnumerateArray().ToList();

        await Assert.That(list.Select(u => u.GetProperty("userId").GetString()!)).IsEquivalentTo(new[] { "usr_friend", "usr_stranger" });
        var friend = list.Single(u => u.GetProperty("userId").GetString() == "usr_friend");
        await Assert.That(friend.GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(friend.GetProperty("memo").GetString()).IsEqualTo("Ally");
        var stranger = list.Single(u => u.GetProperty("userId").GetString() == "usr_stranger");
        await Assert.That(stranger.GetProperty("isFriend").GetBoolean()).IsFalse();
        await Assert.That(stranger.GetProperty("note").GetString()).IsEqualTo("met at the bar");
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(before);
    }

    [Test, Issue(1225)]
    public async Task Issue_1225_notes_are_copied_into_memos_without_losing_a_memo_or_a_note()
    {
        await using var app = await VrcxScenario.StartAsync();
        foreach (var id in new[] { "usr_new", "usr_memo", "usr_held", "usr_full", "usr_left_out" })
        {
            app.Vrchat.User(id, id);
            app.Vrchat.UserNote(id, $"note of {id}");
        }
        await app.LoginAsync();
        var full = new string('x', 16380);
        await app.Api.PutAsJsonAsync("/1/users/usr_memo/memo", new { memo = "Nick\nold text" });
        await app.Api.PutAsJsonAsync("/1/users/usr_held/memo", new { memo = "Nick\r\nnote of usr_held" });
        await app.Api.PutAsJsonAsync("/1/users/usr_full/memo", new { memo = full });
        var before = app.Vrchat.Calls.Count;

        var result = await CopyAsync(app, "usr_new", "usr_memo", "usr_held", "usr_full", "usr_nobody", "usr_new");

        await Assert.That(result.GetProperty("copied").GetInt32()).IsEqualTo(2);
        await Assert.That(result.GetProperty("unchanged").GetInt32()).IsEqualTo(1);
        await Assert.That(result.GetProperty("tooLong").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "usr_full" });
        var memos = await MemosAsync(app);
        await Assert.That(memos["usr_new"]).IsEqualTo("note of usr_new");
        await Assert.That(memos["usr_memo"]).IsEqualTo("Nick\nold text\nnote of usr_memo");
        await Assert.That(memos["usr_held"]).IsEqualTo("Nick\r\nnote of usr_held");
        await Assert.That(memos["usr_full"]).IsEqualTo(full);
        await Assert.That(memos.ContainsKey("usr_left_out")).IsFalse();
        await using (var db = app.CreateDbContext())
            await Assert.That(await db.UserNotes.CountAsync()).IsEqualTo(5);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(before);

        var again = await CopyAsync(app, "usr_new", "usr_memo");
        await Assert.That(again.GetProperty("copied").GetInt32()).IsEqualTo(0);
        await Assert.That(again.GetProperty("unchanged").GetInt32()).IsEqualTo(2);
    }

    [Test]
    public async Task The_list_and_the_copy_take_as_many_round_trips_for_many_notes_as_for_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        var ids = Enumerable.Range(0, 40).Select(i => $"usr_n{i:D2}").ToArray();
        foreach (var id in ids)
        {
            app.Vrchat.User(id, id);
            app.Vrchat.UserNote(id, "note");
        }
        await app.LoginAsync();

        var list = await app.Sql.CountAsync(() => app.GetJsonAsync($"/1/accounts/{app.AccountId}/user-notes"));
        await Assert.That(list).IsLessThanOrEqualTo(6).Because(app.Sql.Describe());
        var copy = await app.Sql.CountAsync(() => CopyAsync(app, ids));
        await Assert.That(copy).IsLessThanOrEqualTo(8).Because(app.Sql.Describe());
    }

    [Test]
    public async Task An_unknown_account_has_no_notes_to_list_or_copy()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var list = await app.Api.GetAsync("/1/accounts/usr_unknown/user-notes");
        var copy = await app.Api.PostAsJsonAsync("/1/accounts/usr_unknown/user-notes/copy-to-memos", new { userIds = new[] { "usr_a" } });

        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(copy.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}
