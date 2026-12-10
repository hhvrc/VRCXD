using VRCX.Common.Errors;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Groups;

/// <summary>
/// VRChat's group limits from its config (constants.GROUPS): how many groups an account may own and
/// join, as the original's groups tab reads them, and how many links, languages and roles a group may
/// have, as its Edit Group and Roles dialogs read them (upstream 0eff8ee2). The defaults are the
/// original's, for a config that leaves one out.
/// </summary>
public sealed class GroupLimits
{
    // The original's fallbacks for MAX_LINKS, MAX_LANGUAGES and MAX_ROLES. vrchat-limits.json lists
    // them, so the client's defaults in lib/groups/group-limits.ts stay the same.
    public const int DefaultMaxLinks = 3;
    public const int DefaultMaxLanguages = 3;
    public const int DefaultMaxRoles = 50;

    public int MaxOwned { get; init; } = 5;
    public int MaxJoined { get; init; } = 100;
    public int MaxJoinedPlus { get; init; } = 200;
    public int MaxLinks { get; init; } = DefaultMaxLinks;
    public int MaxLanguages { get; init; } = DefaultMaxLanguages;
    public int MaxRoles { get; init; } = DefaultMaxRoles;

    public static GroupLimits FromConfig(System.Text.Json.JsonElement config)
    {
        var defaults = new GroupLimits();
        if (config.ValueKind != System.Text.Json.JsonValueKind.Object
            || !config.TryGetProperty("constants", out var constants) || constants.ValueKind != System.Text.Json.JsonValueKind.Object
            || !constants.TryGetProperty("GROUPS", out var groups) || groups.ValueKind != System.Text.Json.JsonValueKind.Object)
            return defaults;
        int Read(string name, int fallback) => groups.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n > 0 ? n : fallback;
        return new GroupLimits
        {
            MaxOwned = Read("MAX_OWNED", defaults.MaxOwned),
            MaxJoined = Read("MAX_JOINED", defaults.MaxJoined),
            MaxJoinedPlus = Read("MAX_JOINED_PLUS", defaults.MaxJoinedPlus),
            MaxLinks = Read("MAX_LINKS", defaults.MaxLinks),
            MaxLanguages = Read("MAX_LANGUAGES", defaults.MaxLanguages),
            MaxRoles = Read("MAX_ROLES", defaults.MaxRoles),
        };
    }

    /// <summary>Whether an edit could be over a limit at all: only then is the config worth asking for.</summary>
    public static bool MayExceedDefaults(int links, int languages) => links > DefaultMaxLinks || languages > DefaultMaxLanguages;

    /// <summary>The problem when an edit has more links or languages than these limits allow.</summary>
    public VrcxProblem? Refuse(int links, int languages) =>
        links > MaxLinks || languages > MaxLanguages
            ? GroupError.OverLimits($"At most {MaxLinks} links and {MaxLanguages} languages")
            : null;
}
