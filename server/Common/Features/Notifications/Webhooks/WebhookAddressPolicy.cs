using System.Net;
using System.Net.Sockets;

namespace VRCX.Common.Features.Notifications.Webhooks;

/// <summary>What kind of place an address is, for deciding whether the server may post to it.</summary>
public enum WebhookAddressKind
{
    /// <summary>Somewhere on the internet.</summary>
    Public,
    /// <summary>This machine or its own network: loopback, the private ranges, carrier NAT.</summary>
    Private,
    /// <summary>Never posted to: link-local (where cloud metadata services live), multicast, unspecified and reserved addresses.</summary>
    Forbidden,
}

/// <summary>
/// Where the server may send a webhook. The address is typed by whoever holds the API token and the
/// server posts to it from inside its own network, so without this a webhook could be pointed at
/// the cloud metadata service, the database's admin page or a router (server-side request forgery).
/// </summary>
public static class WebhookAddressPolicy
{
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// The address as an absolute URI when its form is acceptable, else why it is not. Checks what
    /// can be told without the network: the scheme, no user name or password, and a host that is
    /// not a refused literal address. A host name is resolved and checked when a message is sent.
    /// </summary>
    public static Result<Uri> Parse(string? url, bool allowPrivate)
    {
        var text = url?.Trim() ?? "";
        if (text.Length == 0) return Refused("The address is empty");
        if (text.Length > MaxUrlLength) return Refused($"The address is longer than {MaxUrlLength} characters");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return Refused("The address is not a full URL");
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && allowPrivate))
            return Refused("The address must start with https://");
        if (uri.UserInfo.Length > 0) return Refused("The address must not hold a user name or password");
        if (uri.Host.Length == 0) return Refused("The address has no host");
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal) && Check(uri, [literal], allowPrivate) is { } refusal)
            return Refused(refusal);
        return uri;

        static Problems.VrcxProblem Refused(string why) => Errors.WebhookError.InvalidUrl(why);
    }

    /// <summary>
    /// Why the server will not post to <paramref name="uri"/> at these addresses, or null when it
    /// may. Every address the host resolves to has to pass, so a name with one public and one
    /// internal address cannot be used to reach the internal one. Plain http is only for the
    /// private addresses the server option lets in, never across the internet.
    /// </summary>
    public static string? Check(Uri uri, IReadOnlyCollection<IPAddress> addresses, bool allowPrivate)
    {
        if (addresses.Count == 0) return "The host has no address";
        foreach (var address in addresses)
        {
            switch (Classify(address))
            {
                case WebhookAddressKind.Forbidden:
                    return "The host is a link-local, metadata or reserved address, which is never posted to";
                case WebhookAddressKind.Private when !allowPrivate:
                    return "The host is on this server's own machine or private network (VRCX:Webhooks:AllowPrivateAddresses lets those in)";
                case WebhookAddressKind.Public when uri.Scheme != Uri.UriSchemeHttps:
                    return "Plain http is only allowed to private addresses; use https";
            }
        }
        return null;
    }

    public static WebhookAddressKind Classify(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork) return ClassifyV4(bytes);
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return WebhookAddressKind.Forbidden;

        if (address.Equals(IPAddress.IPv6Loopback)) return WebhookAddressKind.Private;
        if (address.Equals(IPAddress.IPv6Any)) return WebhookAddressKind.Forbidden;
        // fe80::/10 link-local, fec0::/10 the old site-local, ff00::/8 multicast.
        if (bytes[0] == 0xFE && (bytes[1] & 0xC0) is 0x80 or 0xC0) return WebhookAddressKind.Forbidden;
        if (bytes[0] == 0xFF) return WebhookAddressKind.Forbidden;
        // fc00::/7 unique local, which also holds AWS's fd00:ec2::254 metadata address.
        if ((bytes[0] & 0xFE) == 0xFC) return bytes.AsSpan(0, 4).SequenceEqual<byte>([0xFD, 0x00, 0x0E, 0xC2]) ? WebhookAddressKind.Forbidden : WebhookAddressKind.Private;
        // Addresses that carry an IPv4 one are what that one is: ::a.b.c.d, NAT64 (64:ff9b::/96) and 6to4 (2002::/16).
        if (bytes.AsSpan(0, 12).SequenceEqual<byte>([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])) return Stricter(ClassifyV4(bytes[12..]));
        if (bytes.AsSpan(0, 12).SequenceEqual<byte>([0x00, 0x64, 0xFF, 0x9B, 0, 0, 0, 0, 0, 0, 0, 0])) return ClassifyV4(bytes[12..]);
        if (bytes[0] == 0x20 && bytes[1] == 0x02) return ClassifyV4(bytes[2..6]);
        return WebhookAddressKind.Public;

        // ::/96 has no use left on the internet, so nothing in it counts as public.
        static WebhookAddressKind Stricter(WebhookAddressKind kind) => kind == WebhookAddressKind.Public ? WebhookAddressKind.Forbidden : kind;
    }

    private static WebhookAddressKind ClassifyV4(byte[] b) => (b[0], b[1]) switch
    {
        (127, _) => WebhookAddressKind.Private,                    // loopback
        (10, _) => WebhookAddressKind.Private,                     // RFC 1918
        (172, >= 16 and <= 31) => WebhookAddressKind.Private,
        (192, 168) => WebhookAddressKind.Private,
        (100, >= 64 and <= 127) => WebhookAddressKind.Private,     // carrier NAT, also Tailscale
        (0, _) => WebhookAddressKind.Forbidden,                    // "this network"
        (169, 254) => WebhookAddressKind.Forbidden,                // link-local: 169.254.169.254 is the metadata service
        (192, 0) when b[2] == 0 => WebhookAddressKind.Forbidden,   // protocol assignments, 192.0.0.192 is Oracle's metadata
        (198, 18 or 19) => WebhookAddressKind.Forbidden,           // benchmarking
        ( >= 224, _) => WebhookAddressKind.Forbidden,              // multicast, reserved, broadcast
        _ => WebhookAddressKind.Public,
    };

    /// <summary>
    /// What the API and the log show of an address instead of the address: its host and its last
    /// four characters, enough to tell two webhooks apart and too little to post with. A short
    /// path shows the host only, since four characters would be most of it.
    /// </summary>
    public static string Mask(Uri uri)
    {
        var rest = uri.PathAndQuery.TrimStart('/');
        return rest.Length >= 16 ? $"{uri.Host}/...{rest[^4..]}" : rest.Length > 0 ? $"{uri.Host}/..." : uri.Host;
    }
}

/// <summary>Turns a webhook's host name into addresses. Its own service so tests never ask a real name server.</summary>
public interface IWebhookHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

public sealed class DnsWebhookHostResolver : IWebhookHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken);
}
