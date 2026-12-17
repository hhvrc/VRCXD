using System.Text.Json;
using VRCX.Common.Errors;

namespace VRCX.Common.Features.Search;

/// <summary>
/// The Search page's Avatar tab against a remote avatar database, as the original's lookupAvatars
/// asks one: the provider's address with the search added, the install id in a header, and the
/// avatars it answers. Nothing here asks VRChat.
/// </summary>
public sealed class AvatarDatabaseSearch(IHttpClientFactory http, SearchStore searchStore)
{
    public const string ClientName = "avatar-database";

    /// <summary>The original identifies itself to avatar databases as "VRCX &lt;version&gt;".</summary>
    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        var version = typeof(AvatarDatabaseSearch).Assembly.GetName().Version;
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"VRCX {version?.ToString(3) ?? "2.0.0"}");
    }

    /// <summary>
    /// The avatars <paramref name="provider"/> finds for a name, or an author's avatars when
    /// <paramref name="authorId"/> is given. A file lookup returns one object, exposed as a list like other searches.
    /// </summary>
    public async Task<Result<JsonElement>> SearchAsync(string provider, string? search, string? authorId, string? fileId, CancellationToken ct)
    {
        if (!Uri.TryCreate(provider, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return SearchError.BadProvider;
        var separator = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        // The original's lookupAvatars: a name search asks for up to 5000; an author's avatars, for the
        // user page's Avatars tab, are asked for by authorId alone.
        var query = !string.IsNullOrEmpty(fileId) ? $"fileId={Uri.EscapeDataString(fileId)}"
            : !string.IsNullOrEmpty(authorId) ? $"authorId={Uri.EscapeDataString(authorId)}" : $"search={Uri.EscapeDataString(search ?? "")}&n=5000";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{uri}{separator}{query}");
        request.Headers.Referrer = new Uri("https://vrcx.app");
        request.Headers.TryAddWithoutValidation("VRCX-ID", await searchStore.VrcxIdAsync(ct));
        try
        {
            using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) return SearchError.ProviderFailed($"{(int)response.StatusCode} {body[..Math.Min(body.Length, 200)]}");
            using var parsed = JsonDocument.Parse(body);
            var json = parsed.RootElement;
            if (!string.IsNullOrEmpty(fileId))
                return JsonSerializer.SerializeToElement<JsonElement[]>(json.ValueKind == JsonValueKind.Object ? [json] : []);
            return json.ValueKind == JsonValueKind.Array ? json.Clone() : JsonSerializer.SerializeToElement(Array.Empty<JsonElement>());
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException)
        {
            return SearchError.ProviderFailed(e.Message);
        }
    }
}
