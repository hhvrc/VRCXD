using System.Text.RegularExpressions;

namespace VRCX.Vrchat;

/// <summary>
/// The file id and version in a VRChat file or image URL, as the original's extractFileId and
/// extractFileVersion read them (src/shared/utils/fileUtils.js).
/// </summary>
public static partial class VrchatFileUrl
{
    /// <summary>The file_… id in the URL, or null.</summary>
    public static string? FileId(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var match = FileIdPattern().Match(url);
        return match.Success ? match.Value : null;
    }

    /// <summary>The version after the file id (…/file_…/3/…), or null.</summary>
    public static int? Version(string? url) =>
        !string.IsNullOrEmpty(url) && FileVersionPattern().Match(url) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var version)
            ? version
            : null;

    [GeneratedRegex("file_[0-9A-Za-z-]+")]
    private static partial Regex FileIdPattern();

    // Case-insensitive, as the original's /(?:\/file_[0-9A-Za-z-]+\/)([0-9]+)/gi.
    [GeneratedRegex(@"/file_[0-9A-Za-z-]+/([0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FileVersionPattern();
}
