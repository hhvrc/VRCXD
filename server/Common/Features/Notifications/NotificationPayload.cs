using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Notifications;

internal static class NotificationPayload
{
    // The client reads both generations through one details object. Keep the original
    // payloads separate in storage and prefer the explicit v2 details on a name clash.
    public static JsonDocument? ForClient(JsonDocument? data, JsonDocument? details)
    {
        if (details?.RootElement.ValueKind != JsonValueKind.Object) return data ?? details;
        if (data?.RootElement.ValueKind != JsonValueKind.Object) return details;
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in data.RootElement.EnumerateObject()) fields[field.Name] = field.Value;
        foreach (var field in details.RootElement.EnumerateObject()) fields[field.Name] = field.Value;
        return JsonSerializer.SerializeToDocument(fields);
    }

    public static string ForDelivery(Notification row)
    {
        if (row.Type != "boop") return row.Message;
        var emojiId = row.V2Details?.RootElement.StringOrNull("emojiId") ?? row.Details?.RootElement.StringOrNull("emojiId");
        return BoopMessage(row.Title, row.Message, emojiId);
    }

    // The original's applyBoopLegacyHandling uses the title and labels default emoji.
    public static string BoopMessage(string? title, string? message, string? emojiId)
    {
        if (string.IsNullOrEmpty(title)) return message ?? "";
        return emojiId?.StartsWith("default_", StringComparison.Ordinal) == true ? $"{title} {emojiId[8..]}" : title;
    }
}
