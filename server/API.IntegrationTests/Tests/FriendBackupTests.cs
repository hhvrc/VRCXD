using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class FriendBackupTests
{
    // People forgot to export their friend list, and had an old one when they needed it.
    [Test, Regressions.Issue(1959)]
    public async Task Issue_1959_nightly_friend_export_only_includes_current_friends_and_public_names()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docker-compose.yml"))) dir = dir.Parent;
        var compose = await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "docker-compose.yml"));
        await Assert.That(compose).Contains("BACKUP_FRIENDS:-false");
        var sql = compose.Split("psql -XAt -v ON_ERROR_STOP=1 -c \"")[1].Split('"')[0];

        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_keep", "Kept, friend");
        app.Vrchat.Friend("usr_gone", "Former friend");
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        var ended = await db.Friendships.SingleAsync(f => f.FriendUserId == "usr_gone");
        ended.EndedAt = app.Time.GetUtcNow();
        await db.SaveChangesAsync();

        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var json = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var friend = json.RootElement.EnumerateArray().Single();
        await Assert.That(friend.GetProperty("friend_user_id").GetString()).IsEqualTo("usr_keep");
        await Assert.That(friend.GetProperty("owner_user_id").GetString()).IsEqualTo(app.AccountId);
        await Assert.That(friend.GetProperty("display_name").GetString()).IsEqualTo("Kept, friend");
        await Assert.That(friend.EnumerateObject().Count()).IsEqualTo(4);
    }
}
