using System.Text.RegularExpressions;

namespace VRCX.Common.Features.Desktop;

/// <summary>
/// The links the game may be launched with or handed: a <c>vrchat://launch</c> link as the client
/// builds it and nothing else, since anything more could carry arguments to the game's command
/// line. The agent checks the same on the PC (<c>is_valid_launch_url</c>); both are held to
/// Common/Protos/launch-url-cases.json.
/// </summary>
public static partial class LaunchUrl
{
    public static bool IsValid(string? url) => url is not null && Pattern().IsMatch(url);

    // \z, not $: .NET's $ also matches before a final newline.
    [GeneratedRegex(@"^vrchat://launch\?ref=vrcx\.app&id=[A-Za-z0-9_:~().\-]+(&shortName=[A-Za-z0-9_\-]+)?\z")]
    private static partial Regex Pattern();
}
