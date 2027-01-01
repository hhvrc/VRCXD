using System.Text.Json;
using VRCX.Common.Features.Notifications.Routing;

namespace VRCX.Common.Tests;

// NotificationKinds against the table the client's settings dialogs are held to as well:
// Common/Protos/notification-kinds.json, the original's feedFilters.js. The two sides used to agree
// by hand; a kind added to one and not the other would show a row the server ignores, or decide
// for a kind the page cannot set. The project copies the file next to the tests.
public class NotificationKindsTableTests
{
    private static readonly string TablePath = Path.Combine(AppContext.BaseDirectory, "notification-kinds.json");

    private static async Task<JsonElement> TableAsync()
    {
        using var table = JsonDocument.Parse(await File.ReadAllTextAsync(TablePath));
        return table.RootElement.Clone();
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static bool Flag(JsonElement kind, string name) => kind.TryGetProperty(name, out var v) && v.GetBoolean();

    [Test]
    public async Task The_kinds_their_scopes_and_order_are_the_shared_tables()
    {
        var table = await TableAsync();
        var expected = table.GetProperty("kinds").EnumerateArray()
            .Select(k => $"{k.GetProperty("key").GetString()} [{string.Join(",", Strings(k.GetProperty("scopes")))}]{(Flag(k, "wristOnly") ? " wrist only" : "")}")
            .ToArray();
        var actual = NotificationKinds.All
            .Select(k => $"{k.Key} [{string.Join(",", k.Scopes)}]{(k.WristOnly ? " wrist only" : "")}")
            .ToArray();

        await Assert.That(actual).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_channels_and_conditions_are_the_shared_tables()
    {
        var table = await TableAsync();

        await Assert.That(NotificationChannels.All).IsEquivalentTo(Strings(table.GetProperty("channels")), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(NotificationKinds.Conditions).IsEquivalentTo(Strings(table.GetProperty("conditions")), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
