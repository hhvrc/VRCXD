using System.Text.Json;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Gallery;

/// <summary>One image of a cosmetic: base (still), introAnimation (played once) or mainAnimation.</summary>
public sealed record CosmeticAsset(string Type, string Url, int? TotalDurationMs);

/// <summary>A cosmetic template from VRChat's index, as the original's IconFrame and ProfileEffect use it.</summary>
/// <remarks>
/// A nameplate effect also has the two hex colours (no #) of the gradient behind it. The product and
/// listings that sell it are what the original's useStoreShelves.getListingCosmetics matches a store
/// listing to, for the listing's hover preview (upstream 71e5dce7).
/// </remarks>
public sealed record CosmeticResponse(string Id, string? Name, IReadOnlyList<CosmeticAsset> Assets, string? GradientStart, string? GradientEnd,
    string ItemType, string? ProductId, IReadOnlyList<string> PublishedListings);

/// <summary>
/// Reads VRChat's cosmetics index (icon frames, profile effects, nameplate effects) into the
/// templates the client draws. The index's shape is VRChat's and loose, so what is missing is
/// skipped rather than failed.
/// </summary>
public static class CosmeticCatalogue
{
    public static List<CosmeticResponse> Read(JsonElement index, string kind)
    {
        var found = new List<CosmeticResponse>();
        if (index.ValueKind != JsonValueKind.Array) return found;
        foreach (var item in index.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.StringOrNull("id") is not { } id) continue;
            var assets = new List<CosmeticAsset>();
            var hasMetadata = item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object;
            if (hasMetadata && metadata.TryGetArray("assets", out var list))
            {
                foreach (var asset in list.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object || asset.StringOrNull("type") is not { } type || asset.StringOrNull("url") is not { Length: > 0 } url) continue;
                    int? duration = asset.TryGetProperty("totalDurationMs", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var ms) ? ms : null;
                    assets.Add(new CosmeticAsset(type, url, duration));
                }
            }
            var listings = new List<string>();
            if (item.TryGetArray("publishedListings", out var published))
            {
                // Ids, or listings that carry theirs.
                foreach (var listing in published.EnumerateArray())
                {
                    var listingId = listing.ValueKind == JsonValueKind.String ? listing.GetString()
                        : listing.ValueKind == JsonValueKind.Object ? listing.StringOrNull("listingId") ?? listing.StringOrNull("id") : null;
                    if (!string.IsNullOrEmpty(listingId)) listings.Add(listingId);
                }
            }
            found.Add(new CosmeticResponse(id, item.StringOrNull("name"), assets,
                hasMetadata ? metadata.StringOrNull("gradientStart") : null, hasMetadata ? metadata.StringOrNull("gradientEnd") : null,
                item.StringOrNull("itemType") ?? kind, item.StringOrNull("productId"), listings));
        }
        return found;
    }
}
