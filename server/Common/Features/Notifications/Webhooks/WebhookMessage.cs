using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRCX.Common.Features.Notifications.Webhooks;

public enum WebhookSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>A named value shown under a message's text, such as the account or when the next login is due.</summary>
public sealed record WebhookField(string Name, string Value);

/// <summary>
/// What the server tells an owner through their webhook, before it is put into the receiver's
/// shape. <see cref="Event"/> is the stable name a receiving program can switch on
/// (<c>session_lost</c>, <c>session_recovered</c>, <c>test</c>); the rest is for a person.
/// </summary>
public sealed record WebhookMessage(string Event, string Title, string Text, WebhookSeverity Severity, DateTimeOffset At)
{
    public IReadOnlyList<WebhookField> Fields { get; init; } = [];
}

/// <summary>The shapes a message can be sent in.</summary>
public static class WebhookFormats
{
    /// <summary>The JSON a Discord webhook takes: one embed.</summary>
    public const string Discord = "discord";
    /// <summary>A small JSON document of our own, for anything else that takes a POST.</summary>
    public const string Plain = "plain";

    public static bool IsKnown(string? format) => format is Discord or Plain;

    /// <summary>The message as the JSON body for <paramref name="format"/>.</summary>
    public static string Render(string format, WebhookMessage message) => format switch
    {
        Discord => DiscordWebhookRenderer.Render(message),
        Plain => PlainWebhookRenderer.Render(message),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown webhook format"),
    };
}

/// <summary>
/// <c>{"event","title","text","severity","at","fields":[{"name","value"}]}</c>: what a script or a
/// chat bridge needs, and nothing a receiver has to know VRCXD for.
/// </summary>
public static class PlainWebhookRenderer
{
    public static string Render(WebhookMessage message) => new JsonObject
    {
        ["event"] = message.Event,
        ["title"] = message.Title,
        ["text"] = message.Text,
        ["severity"] = message.Severity.ToString().ToLowerInvariant(),
        ["at"] = message.At.ToUniversalTime().ToString("O"),
        ["fields"] = new JsonArray([.. message.Fields.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["value"] = f.Value })]),
    }.ToJsonString(JsonSerializerOptions.Web);
}

/// <summary>Discord's "execute webhook" body: one embed, coloured by severity, that pings nobody.</summary>
public static class DiscordWebhookRenderer
{
    // Discord refuses a whole message over any of its embed limits, so each part is cut to its own.
    private const int TitleLimit = 256, TextLimit = 4096, FieldNameLimit = 256, FieldValueLimit = 1024, FieldLimit = 25;

    public static string Render(WebhookMessage message) => new JsonObject
    {
        ["username"] = "VRCXD",
        // Names from VRChat can hold "@everyone"; nothing in a message may mention anyone.
        ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
        ["embeds"] = new JsonArray(new JsonObject
        {
            ["title"] = Clip(message.Title, TitleLimit),
            ["description"] = Clip(message.Text, TextLimit),
            ["color"] = Colour(message.Severity),
            ["timestamp"] = message.At.ToUniversalTime().ToString("O"),
            ["fields"] = new JsonArray([.. message.Fields.Take(FieldLimit).Select(f => (JsonNode)new JsonObject
            {
                ["name"] = Clip(f.Name, FieldNameLimit),
                // Discord refuses an embed with an empty field value.
                ["value"] = f.Value.Length == 0 ? "-" : Clip(f.Value, FieldValueLimit),
                ["inline"] = true,
            })]),
        }),
    }.ToJsonString(JsonSerializerOptions.Web);

    private static int Colour(WebhookSeverity severity) => severity switch
    {
        WebhookSeverity.Success => 0x2ECC71,
        WebhookSeverity.Warning => 0xF1C40F,
        WebhookSeverity.Error => 0xE74C3C,
        _ => 0x3498DB,
    };

    private static string Clip(string text, int limit) => text.Length > limit ? text[..(limit - 3)] + "..." : text;
}
