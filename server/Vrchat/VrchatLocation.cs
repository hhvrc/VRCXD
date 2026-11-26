namespace VRCX.Vrchat;

/// <summary>
/// A parsed VRChat location tag: "wrld_...:12345~hidden(usr_...)~region(eu)~nonce(...)",
/// or one of the sentinel values "offline", "private", "traveling". A port of the original's
/// parseLocation (legacy/src/shared/utils/locationParser.js); the cases in
/// Common/Protos/location-cases.json hold it and the client's parser to the same answers.
/// </summary>
public sealed record VrchatLocation
{
    /// <summary>The tag as it was given, a short name included.</summary>
    public required string Tag { get; init; }
    public bool IsOffline { get; init; }
    public bool IsPrivate { get; init; }
    public bool IsTraveling { get; init; }
    /// <summary>"wrld_..." or "" for the sentinels and local test worlds.</summary>
    public string WorldId { get; init; } = "";
    /// <summary>The part after the colon, with any "&amp;shortName=" stripped; "" when there is none.</summary>
    public string InstanceId { get; init; } = "";
    /// <summary>The numeric/alphanumeric instance name before the first "~".</summary>
    public string InstanceName { get; init; } = "";
    /// <summary>
    /// The instance type as VRChat's API spells it: public, hidden (friends+), friends, private
    /// (invite/invite+), group. It is what an instance row stores.
    /// </summary>
    public string AccessType { get; init; } = "public";
    /// <summary>
    /// The original's accessType: public, invite, invite+, friends, friends+, group; "" for a tag
    /// without an instance part.
    /// </summary>
    public string OriginalAccessType { get; init; } = "";
    /// <summary>The original's accessTypeName: <see cref="OriginalAccessType"/>, or groupPublic / groupPlus by the group access type.</summary>
    public string OriginalAccessTypeName { get; init; } = "";
    /// <summary>
    /// The English label of <see cref="OriginalAccessTypeName"/> as the original's translateAccessType
    /// builds it: Public, Friends+, Friends, Invite+, Invite, Group, Group Public, Group Plus. "" for
    /// a tag without an instance part.
    /// </summary>
    public string AccessTypeName { get; init; } = "";
    /// <summary>The instance owner's user id (hidden/friends/private instances).</summary>
    public string? OwnerUserId { get; init; }
    public string? GroupId { get; init; }
    /// <summary>public, plus or members - only for group instances.</summary>
    public string? GroupAccessType { get; init; }
    public string? Region { get; init; }
    public string? Nonce { get; init; }
    public bool CanRequestInvite { get; init; }
    public bool AgeGate { get; init; }
    public bool Strict { get; init; }
    public string? ShortName { get; init; }

    /// <summary>Location + instance: "wrld_x:1~..." - the id an Instance row is keyed on. "" for sentinels.</summary>
    public string InstanceLocation => WorldId.Length > 0 && InstanceId.Length > 0 ? $"{WorldId}:{InstanceId}" : "";

    /// <summary>
    /// True for a joinable world instance (not offline/private/traveling/local, has an instance part).
    /// Stricter than the original's isRealInstance, which is true for a world id alone: here it says
    /// that <see cref="InstanceLocation"/> can key an instance row.
    /// </summary>
    public bool IsRealInstance => InstanceLocation.Length > 0;

    public static VrchatLocation Parse(string? tag)
    {
        tag ??= "";
        switch (tag)
        {
            case "offline" or "offline:offline":
                return new VrchatLocation { Tag = tag, IsOffline = true };
            case "private" or "private:private":
                return new VrchatLocation { Tag = tag, IsPrivate = true };
            case "traveling" or "traveling:traveling":
                return new VrchatLocation { Tag = tag, IsTraveling = true };
        }
        // As the original, an empty tag is nothing at all: not offline, and not a world.
        if (tag.Length == 0 || tag.StartsWith("local", StringComparison.Ordinal))
            return new VrchatLocation { Tag = tag };

        // The original finds the colon before it cuts the short name off, so a colon that is only in
        // the short name still makes an (empty) instance part.
        var given = tag;
        var colon = tag.IndexOf(':');
        string? shortName = null;
        var shortNameIndex = tag.IndexOf("&shortName=", StringComparison.Ordinal);
        if (shortNameIndex >= 0)
        {
            shortName = tag[(shortNameIndex + "&shortName=".Length)..];
            tag = tag[..shortNameIndex];
        }

        if (colon < 0)
            return new VrchatLocation { Tag = given, WorldId = tag, ShortName = shortName };

        var worldId = colon < tag.Length ? tag[..colon] : tag;
        var instanceId = colon < tag.Length ? tag[(colon + 1)..] : "";
        var segments = instanceId.Split('~');
        var instanceName = segments[0];

        string? hiddenId = null, friendsId = null, privateId = null, groupId = null, groupAccessType = null, region = null, nonce = null;
        var canRequestInvite = false;
        var ageGate = false;
        var strict = false;
        foreach (var segment in segments.Skip(1))
        {
            // As the original: without a closing parenthesis the whole segment is the key, so
            // "hidden(usr_x" names nothing. A repeated key keeps its last value.
            var open = segment.IndexOf('(');
            var close = open >= 0 ? segment.LastIndexOf(')') : -1;
            var key = close >= 0 ? segment[..open] : segment;
            var value = open < close ? segment[(open + 1)..close] : "";
            switch (key)
            {
                case "hidden": hiddenId = value; break;
                case "friends": friendsId = value; break;
                case "private": privateId = value; break;
                case "group": groupId = value; break;
                case "groupAccessType": groupAccessType = value; break;
                case "canRequestInvite": canRequestInvite = true; break;
                case "ageGate": ageGate = true; break;
                case "strict": strict = true; break;
                case "region": region = value; break;
                case "nonce": nonce = value; break;
            }
        }

        // The original's rank when a tag names more than one access: private, friends, hidden, then
        // group, whatever their order. The owner is the winning tag's.
        var (accessType, original, ownerUserId) =
            privateId is not null ? ("private", canRequestInvite ? "invite+" : "invite", privateId)
            : friendsId is not null ? ("friends", "friends", friendsId)
            : hiddenId is not null ? ("hidden", "friends+", hiddenId)
            : groupId is not null ? ("group", "group", (string?)null)
            : ("public", "public", null);
        // The original names the access after the group access type, whatever the access type is.
        var originalName = groupAccessType switch
        {
            "public" => "groupPublic",
            "plus" => "groupPlus",
            _ => original,
        };

        return new VrchatLocation
        {
            Tag = given,
            WorldId = worldId,
            InstanceId = instanceId,
            InstanceName = instanceName,
            AccessType = accessType,
            OriginalAccessType = original,
            OriginalAccessTypeName = originalName,
            AccessTypeName = originalName switch
            {
                "public" => "Public",
                "invite" => "Invite",
                "invite+" => "Invite+",
                "friends" => "Friends",
                "friends+" => "Friends+",
                "groupPublic" => "Group Public",
                "groupPlus" => "Group Plus",
                _ => "Group",
            },
            OwnerUserId = ownerUserId,
            GroupId = groupId,
            GroupAccessType = groupAccessType,
            Region = region,
            Nonce = nonce,
            CanRequestInvite = canRequestInvite,
            AgeGate = ageGate,
            Strict = strict,
            ShortName = shortName,
        };
    }
}
