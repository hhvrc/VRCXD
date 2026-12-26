using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;
using Vrc = VRCX.Vrchat.Models;
// Entity names that also exist as API models resolve to the entities here; the API side is Vrc.*.
using User = VRCX.Common.VrcxDb.User;
using World = VRCX.Common.VrcxDb.World;
using Avatar = VRCX.Common.VrcxDb.Avatar;
using Instance = VRCX.Common.VrcxDb.Instance;
using Group = VRCX.Common.VrcxDb.Group;
using GroupRole = VRCX.Common.VrcxDb.GroupRole;
using GroupMember = VRCX.Common.VrcxDb.GroupMember;
using Notification = VRCX.Common.VrcxDb.Notification;
using Favorite = VRCX.Common.VrcxDb.Favorite;
using FavoriteGroup = VRCX.Common.VrcxDb.FavoriteGroup;
using PlayerModeration = VRCX.Common.VrcxDb.PlayerModeration;
using UserNote = VRCX.Common.VrcxDb.UserNote;

namespace VRCX.Common.Services.Ingestion;

/// <summary>
/// The one place VRChat API objects become rows. Every method takes the
/// caller's DbContext and does not save: the caller decides the unit of
/// work. Upserts compare against what is stored and write *Change rows only
/// when a value we already knew actually changed - a first sighting is never
/// a "change", and an endpoint that does not carry a field never clears it.
/// </summary>
public sealed class VrchatStore(ILogger<VrchatStore> logger, IPresenceCache presenceCache, IAvatarImageResolver avatarImages, Sessions.CurrentUserCache currentUsers)
{
    // ---- preloading --------------------------------------------------------

    // A loop over a list VRChat returned (friends, groups, favorites) looks each item up by key.
    // Loading them all in one query first, and remembering which keys were asked for, lets those
    // lookups answer from the change tracker: a key loaded and not tracked does not exist.

    private static async ValueTask<T?> FindAsync<T>(VrcxContext db, DbSet<T> set, string key, CancellationToken ct) where T : class
    {
        if (!db.Preloaded.Contains<T>(key)) return await set.FindAsync([key], ct);
        return Tracked(db, set, [key]);
    }

    private static T? Tracked<T>(VrcxContext db, DbSet<T> set, object?[] key) where T : class
    {
        // A key lookup in the identity map; nothing a DetectChanges would find changes a key.
        var detect = db.ChangeTracker.AutoDetectChangesEnabled;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return set.Local.FindEntryUntyped(key)?.Entity;
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = detect;
        }
    }

    private static List<string> NotPreloaded<T>(VrcxContext db, IEnumerable<string?> keys) =>
        keys.OfType<string>().Where(k => k.Length > 0 && !db.Preloaded.Contains<T>(k)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Loads the rows with these ids in one query, so the upserts that follow need none each.</summary>
    private static async Task PreloadAsync<T>(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) where T : class
    {
        var keys = NotPreloaded<T>(db, ids);
        if (keys.Count == 0) return;
        // Each of these tables is keyed by a text column Id alone.
        await db.Set<T>().Where(e => keys.Contains(EF.Property<string>(e, "Id"))).LoadAsync(ct);
        db.Preloaded.Add<T>(keys);
    }

    public static Task PreloadUsersAsync(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) => PreloadAsync<User>(db, ids, ct);

    public static Task PreloadWorldsAsync(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) => PreloadAsync<World>(db, ids, ct);

    public static Task PreloadAvatarsAsync(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) => PreloadAsync<Avatar>(db, ids, ct);

    public static Task PreloadGroupsAsync(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) => PreloadAsync<Group>(db, ids, ct);

    public static Task PreloadGroupRolesAsync(VrcxContext db, IEnumerable<string?> ids, CancellationToken ct) => PreloadAsync<GroupRole>(db, ids, ct);

    /// <summary>One user's memberships of these groups, with their roles.</summary>
    public static async Task PreloadMembershipsAsync(VrcxContext db, string userId, IEnumerable<string?> groupIds, CancellationToken ct)
    {
        var groups = groupIds.OfType<string>().Where(g => !db.Preloaded.Contains<GroupMember>(MembershipKey(g, userId))).Distinct(StringComparer.Ordinal).ToList();
        if (groups.Count == 0) return;
        await db.GroupMembers.Include(m => m.Roles).Where(m => m.UserId == userId && groups.Contains(m.GroupId)).LoadAsync(ct);
        db.Preloaded.Add<GroupMember>(groups.Select(g => MembershipKey(g, userId)));
    }

    private static string MembershipKey(string groupId, string userId) => groupId + "\n" + userId;

    public static async Task PreloadNotificationsAsync(VrcxContext db, string ownerId, IEnumerable<string?> ids, CancellationToken ct)
    {
        var keys = ids.OfType<string>().Where(id => !db.Preloaded.Contains<Notification>(NotificationKey(ownerId, id))).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0) return;
        await db.Notifications.Where(n => n.OwnerUserId == ownerId && keys.Contains(n.Id)).LoadAsync(ct);
        db.Preloaded.Add<Notification>(keys.Select(id => NotificationKey(ownerId, id)));
    }

    private static string NotificationKey(string ownerId, string id) => ownerId + "\n" + id;

    /// <summary>The instances behind these location tags, and the worlds, owners and groups an instance row needs.</summary>
    public static async Task PreloadLocationsAsync(VrcxContext db, IEnumerable<string?> tags, CancellationToken ct)
    {
        var locations = tags.OfType<string>().Select(VrchatLocation.Parse).Where(l => l.IsRealInstance).ToList();
        if (locations.Count == 0) return;
        var keys = NotPreloaded<Instance>(db, locations.Select(l => l.InstanceLocation));
        if (keys.Count > 0)
        {
            await db.Instances.Where(i => keys.Contains(i.Location)).LoadAsync(ct);
            db.Preloaded.Add<Instance>(keys);
        }
        await PreloadWorldsAsync(db, locations.Select(l => l.WorldId), ct);
        await PreloadUsersAsync(db, locations.Select(l => l.OwnerUserId), ct);
        await PreloadGroupsAsync(db, locations.Select(l => l.GroupId), ct);
    }

    // ---- users ------------------------------------------------------------

    /// <summary>
    /// Stores a user object, without its state: the user inside a pipeline friend event carries a
    /// state that is not to be believed (the original overrides it, "JANK"), and a state written
    /// here would have no presence_events row. Whoever knows the state is to be trusted applies
    /// it through <see cref="ApplyPresenceAsync"/>.
    /// </summary>
    public Task<User> UpsertUserAsync(VrcxContext db, Vrc.User api, DateTimeOffset now, CancellationToken ct) =>
        ApplyUserAsync(db, api.Id, now, ProfileFields(api) with { Platform = api.Platform, Username = api.Username }, ct);

    public Task<User> UpsertCurrentUserAsync(VrcxContext db, CurrentUser api, CancellationToken ct) =>
        UpsertCurrentUserAsync(db, api, DateTimeOffset.UtcNow, ct);

    // whole is false for the pipeline's user-update, which carries only part of the user: it changes
    // the copy GET /me answers from instead of replacing it.
    public Task<User> UpsertCurrentUserAsync(VrcxContext db, CurrentUser api, DateTimeOffset now, CancellationToken ct, bool whole = true)
    {
        if (whole) currentUsers.Set(api);
        else currentUsers.ApplyUpdate(api);
        // auth/user always says offline for state, and its platform is not where the account plays;
        // presence is told separately.
        return ApplyUserAsync(db, api.Id, now, ProfileFields(api), ct);
    }

    /// <summary>
    /// Stores what profile/{id} says, the original's updateUserProfile: the first read sets the
    /// bio quietly, a later difference is a bio change for the feed.
    /// </summary>
    public async Task ApplyProfileAsync(VrcxContext db, string userId, PublicProfile profile, DateTimeOffset now, CancellationToken ct)
    {
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null) return;
        user.ProfileFetchedAt = now;
        if (profile.Badges is not null) user.Badges = profile.Badges.ToList();
        if (profile.Bio is null) return;

        var links = profile.BioLinks?.ToArray() ?? [];
        if (user.Bio is not null && (user.Bio != profile.Bio || !links.SequenceEqual(user.BioLinks)))
        {
            db.UserBioChanges.Add(new UserBioChange
            {
                UserId = userId, ChangedAt = now,
                Bio = profile.Bio, BioLinks = links,
                PreviousBio = user.Bio, PreviousBioLinks = user.BioLinks,
            });
        }
        user.Bio = profile.Bio;
        user.BioLinks = links;
    }

    public Task<User> UpsertFriendAsync(VrcxContext db, LimitedUserFriend api, DateTimeOffset now, CancellationToken ct) =>
        ApplyUserAsync(db, api.Id, now, SummaryFields(api) with
        {
            Username = api.Username,
            Bio = api.Bio,
            BioLinks = api.BioLinks?.ToArray(),
            CurrentAvatarImageUrl = api.CurrentAvatarImageUrl,
            CurrentAvatarThumbnailImageUrl = api.CurrentAvatarThumbnailImageUrl,
            CurrentAvatarTags = api.CurrentAvatarTags?.ToArray(),
            Platform = api.Platform,
            LastLogin = api.LastLogin,
            LastActivity = api.LastActivity,
            LastMobile = api.LastMobile,
        }, ct);

    public Task<User> UpsertSearchResultAsync(VrcxContext db, LimitedUserSearch api, DateTimeOffset now, CancellationToken ct) =>
        ApplyUserAsync(db, api.Id, now, SummaryFields(api) with
        {
            Bio = api.Bio,
            BioLinks = api.BioLinks?.ToArray(),
            Pronouns = api.Pronouns,
            CurrentAvatarImageUrl = api.CurrentAvatarImageUrl,
            CurrentAvatarThumbnailImageUrl = api.CurrentAvatarThumbnailImageUrl,
        }, ct);

    /// <summary>What every shape of a user says the same way.</summary>
    private static UserFields SummaryFields(VrchatUserSummary api) => new()
    {
        DisplayName = api.DisplayName,
        Status = api.Status,
        StatusDescription = api.StatusDescription,
        Tags = api.Tags.ToArray(),
        DeveloperType = api.DeveloperType,
        ProfilePicOverride = api.ProfilePicOverride,
        UserIcon = api.UserIcon,
        IconUrl = api.IconUrl,
        BannerUrl = api.BannerUrl,
        BannerType = api.BannerType,
        IconFrame = api.IconFrame,
        NameplateEffect = api.NameplateEffect,
        ProfileEffect = api.ProfileEffect,
        LastPlatform = api.LastPlatform,
    };

    /// <summary>What GET users/{id} and auth/user both say: everything but the state and the platform, and a full fetch.</summary>
    private static UserFields ProfileFields(VrchatUserProfile api) => SummaryFields(api) with
    {
        Bio = api.Bio,
        BioLinks = api.BioLinks.ToArray(),
        Pronouns = api.Pronouns,
        CurrentAvatarImageUrl = api.CurrentAvatarImageUrl,
        CurrentAvatarThumbnailImageUrl = api.CurrentAvatarThumbnailImageUrl,
        CurrentAvatarTags = api.CurrentAvatarTags.ToArray(),
        DiscordId = api.DiscordId,
        LastLogin = api.LastLogin,
        LastActivity = api.LastActivity,
        LastMobile = api.LastMobile,
        DateJoined = api.DateJoined,
        AgeVerificationStatus = api.AgeVerificationStatus,
        AgeVerified = api.AgeVerified,
        AllowAvatarCopying = api.AllowAvatarCopying,
        IsFullFetch = true,
    };

    /// <summary>A row for a user we only know by reference (author id, log line). Never downgrades a real row.</summary>
    public async Task<User> EnsureUserAsync(VrcxContext db, string userId, string? displayName, DateTimeOffset now, CancellationToken ct)
    {
        var user = await FindAsync(db, db.Users, userId, ct);
        if (user is not null)
        {
            if (user.IsStub && !string.IsNullOrEmpty(displayName) && user.DisplayName != displayName)
            {
                user.DisplayName = displayName;
                user.UpdatedAt = now;
            }
            return user;
        }
        user = new User
        {
            Id = userId,
            DisplayName = string.IsNullOrEmpty(displayName) ? userId : displayName,
            IsStub = true,
            FirstSeenAt = now,
            UpdatedAt = now,
        };
        db.Users.Add(user);
        return user;
    }

    private sealed record UserFields
    {
        public required string DisplayName { get; init; }
        public string? Username { get; init; }
        public string? Bio { get; init; }
        public string[]? BioLinks { get; init; }
        public string? Pronouns { get; init; }
        public string? Status { get; init; }
        public string? StatusDescription { get; init; }
        public string? State { get; init; }
        public string[]? Tags { get; init; }
        public string? DeveloperType { get; init; }
        public string? CurrentAvatarImageUrl { get; init; }
        public string? CurrentAvatarThumbnailImageUrl { get; init; }
        public string[]? CurrentAvatarTags { get; init; }
        public string? ProfilePicOverride { get; init; }
        public string? UserIcon { get; init; }
        public string? IconUrl { get; init; }
        public string? BannerUrl { get; init; }
        public string? BannerType { get; init; }
        public string? IconFrame { get; init; }
        public string? NameplateEffect { get; init; }
        public string? ProfileEffect { get; init; }
        public string? DiscordId { get; init; }
        public string? Platform { get; init; }
        public string? LastPlatform { get; init; }
        public DateTimeOffset? LastLogin { get; init; }
        public DateTimeOffset? LastActivity { get; init; }
        public DateTimeOffset? LastMobile { get; init; }
        public DateOnly? DateJoined { get; init; }
        public string? AgeVerificationStatus { get; init; }
        public bool? AgeVerified { get; init; }
        public bool? AllowAvatarCopying { get; init; }
        public bool IsFullFetch { get; init; }
    }

    private async Task<User> ApplyUserAsync(VrcxContext db, string id, DateTimeOffset now, UserFields f, CancellationToken ct)
    {
        var user = await FindAsync(db, db.Users, id, ct);
        var isNew = user is null;
        if (user is null)
        {
            user = new User { Id = id, DisplayName = f.DisplayName, FirstSeenAt = now, UpdatedAt = now, IsStub = true };
            db.Users.Add(user);
        }
        // A stub (or brand-new row) has no known previous values, so nothing
        // below counts as a change for it.
        var known = !isNew && !user.IsStub;

        // Only public user and friend responses supply this, never the login name from auth/user.
        if (!string.IsNullOrWhiteSpace(f.Username)) user.Username = f.Username;
        if (user.DisplayName != f.DisplayName)
        {
            if (known)
                db.UserDisplayNameChanges.Add(new UserDisplayNameChange { UserId = id, ChangedAt = now, PreviousDisplayName = user.DisplayName, DisplayName = f.DisplayName });
            user.DisplayName = f.DisplayName;
        }

        if (f.Tags is not null)
        {
            var trust = TrustLevel.FromTags(f.Tags);
            if (known && user.TrustLevel != trust)
                db.UserTrustChanges.Add(new UserTrustChange { UserId = id, ChangedAt = now, PreviousTrustLevel = user.TrustLevel, TrustLevel = trust });
            user.Tags = f.Tags;
            user.TrustLevel = trust;
        }

        if (f.Status is not null)
        {
            // The original's sanitizeUserJson: look-alike symbols back to ASCII and no emojis. A row
            // stored before that is compared clean, so the cleanup alone is no status change.
            var description = VrchatText.StatusDescription(f.StatusDescription);
            // The original ignores status changes to or from "offline": that is presence, not a status choice.
            if (known && f.Status != "offline" && user.Status != "offline" && (user.Status != f.Status || VrchatText.StatusDescription(user.StatusDescription) != description))
            {
                db.UserStatusChanges.Add(new UserStatusChange
                {
                    UserId = id, ChangedAt = now,
                    Status = f.Status, StatusDescription = description,
                    PreviousStatus = user.Status, PreviousStatusDescription = user.StatusDescription,
                });
            }
            user.Status = f.Status;
            user.StatusDescription = description;
        }

        // User payloads carry a blank bio and no links now (the real ones are on profile/{id}), so a
        // blank says nothing. ApplyProfileAsync is what can clear a bio.
        if (!string.IsNullOrEmpty(f.Bio))
        {
            var links = f.BioLinks ?? user.BioLinks;
            // Bio null means "never fetched": the first bio we see is not a change.
            if (known && user.Bio is not null && (user.Bio != f.Bio || !links.SequenceEqual(user.BioLinks)))
            {
                db.UserBioChanges.Add(new UserBioChange
                {
                    UserId = id, ChangedAt = now,
                    Bio = f.Bio, BioLinks = links,
                    PreviousBio = user.Bio, PreviousBioLinks = user.BioLinks,
                });
            }
            user.Bio = f.Bio;
            user.BioLinks = links;
        }
        // A partial user must not replace the links of a known profile. Otherwise the
        // next profile read can no longer detect a links-only change.
        else if (user.Bio is null && f.BioLinks is { Length: > 0 })
        {
            user.BioLinks = f.BioLinks;
        }

        // The original's sanitizeUserJson: VRChat's default robot stands in for an avatar it will not
        // show (upstream issue 275), so it does not replace the last real one.
        if (!string.IsNullOrEmpty(f.CurrentAvatarImageUrl) && !f.CurrentAvatarImageUrl.Contains(RobotAvatarFileId, StringComparison.Ordinal))
        {
            user.CurrentAvatarImageUrl = f.CurrentAvatarImageUrl;
            user.CurrentAvatarThumbnailImageUrl = f.CurrentAvatarThumbnailImageUrl;
        }
        // As in the original's userEventCoordinator, only a changed, nonempty avatar banner
        // takes priority over an icon change. Custom icons have no avatar owner.
        if (f.BannerType is not null) user.BannerType = f.BannerType;
        var usesBanner = user.BannerType == "avatarBanner" && !string.IsNullOrEmpty(f.BannerUrl)
            && f.BannerUrl != user.BannerUrl;
        var newImage = usesBanner ? f.BannerUrl : f.IconUrl;
        var oldImage = usesBanner ? user.BannerUrl : user.IconUrl;
        if (known && !string.IsNullOrEmpty(newImage) && oldImage != newImage)
        {
            var current = await avatarImages.ResolveAsync(newImage, ct);
            if (current is { OwnerId.Length: > 0 })
            {
                var previous = string.IsNullOrEmpty(oldImage) ? null : await avatarImages.ResolveAsync(oldImage, ct);
                db.UserAvatarChanges.Add(new UserAvatarChange
                {
                    UserId = id, ChangedAt = now,
                    ImageUrl = newImage, ThumbnailImageUrl = newImage,
                    PreviousImageUrl = previous is { OwnerId.Length: > 0 } ? oldImage : null,
                    PreviousThumbnailImageUrl = previous is { OwnerId.Length: > 0 } ? oldImage : null,
                    AvatarName = current.AvatarName, AvatarOwnerId = current.OwnerId,
                    PreviousAvatarName = previous?.AvatarName, PreviousAvatarOwnerId = previous?.OwnerId,
                    AvatarId = await ResolveAvatarIdByImageAsync(db, newImage, ct),
                });
            }
        }
        // Null means the payload did not say; an empty string is a cosmetic taken off.
        if (f.IconFrame is not null) user.IconFrame = f.IconFrame;
        if (f.NameplateEffect is not null) user.NameplateEffect = f.NameplateEffect;
        if (f.ProfileEffect is not null) user.ProfileEffect = f.ProfileEffect;
        if (f.DiscordId is not null) user.DiscordId = f.DiscordId;
        if (f.IconUrl is not null) user.IconUrl = f.IconUrl;
        if (f.BannerUrl is not null) user.BannerUrl = f.BannerUrl;
        if (f.CurrentAvatarTags is not null) user.CurrentAvatarTags = f.CurrentAvatarTags;

        if (f.Pronouns is not null) user.Pronouns = f.Pronouns;
        if (f.DeveloperType is not null) user.DeveloperType = f.DeveloperType;
        if (f.ProfilePicOverride is not null) user.ProfilePicOverride = f.ProfilePicOverride;
        if (f.UserIcon is not null) user.UserIcon = f.UserIcon;
        if (f.LastPlatform is not null) user.LastPlatform = f.LastPlatform;
        if (f.LastLogin is not null) user.LastLogin = f.LastLogin;
        if (f.LastActivity is not null) user.LastActivity = f.LastActivity;
        if (f.LastMobile is not null) user.LastMobile = f.LastMobile;
        if (f.DateJoined is not null) user.DateJoined = f.DateJoined;
        if (f.AgeVerificationStatus is not null) user.AgeVerificationStatus = f.AgeVerificationStatus;
        if (f.AgeVerified is not null) user.AgeVerified = f.AgeVerified.Value;
        if (f.AllowAvatarCopying is not null) user.AllowAvatarCopying = f.AllowAvatarCopying.Value;
        if (f.IsFullFetch) user.LastFullFetchAt = now;

        if (f.State is not null || f.Platform is not null)
        {
            var before = await GetPresenceAsync(db, user.Id, ct);
            var after = before with { State = f.State is null ? before.State : VrcxEnums.ParseUserState(f.State), Platform = f.Platform ?? before.Platform };
            if (after != before) db.Presence.Change(user.Id, before, after);
        }

        user.IsStub = false;
        user.UpdatedAt = now;
        return user;
    }

    private static async Task<string?> ResolveAvatarIdByImageAsync(VrcxContext db, string imageUrl, CancellationToken ct)
    {
        var local = db.Avatars.Local.FirstOrDefault(a => a.ImageUrl == imageUrl);
        if (local is not null) return local.Id;
        return await db.Avatars.Where(a => a.ImageUrl == imageUrl).Select(a => a.Id).FirstOrDefaultAsync(ct);
    }

    // ---- presence ---------------------------------------------------------

    internal static string? CanonicalLocation(string? location) => location switch
    {
        "traveling:traveling" => "traveling",
        "offline:offline" => "offline",
        "private:private" => "private",
        _ => location,
    };

    /// <summary>Where a user is, including changes this unit of work has not saved yet.</summary>
    public async Task<UserPresence> GetPresenceAsync(VrcxContext db, string userId, CancellationToken ct)
    {
        if (db.Presence.TryGet(userId, out var presence)) return presence;
        presence = await presenceCache.GetAsync(userId, ct);
        db.Presence.Remember(userId, presence);
        return presence;
    }

    /// <summary>The presence of all of these in one read, for a loop that then asks for each.</summary>
    public async Task PreloadPresenceAsync(VrcxContext db, IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var known = await presenceCache.GetManyAsync(userIds, ct);
        foreach (var id in userIds) db.Presence.Remember(id, known.GetValueOrDefault(id) ?? UserPresence.Unknown);
    }

    /// <summary>The state of someone whose presence is not tracked (never a friend): noted, with no presence_events row.</summary>
    public void NoteUntrackedState(VrcxContext db, string userId, UserPresence current, UserState state, string? platform)
    {
        var after = current with { State = state, Platform = platform ?? current.Platform };
        if (after != current) db.Presence.Change(userId, current, after);
    }

    /// <summary>
    /// Records where a user is now. Kind is online/active/offline/location;
    /// repeated identical reports are ignored, so polling the friend list is
    /// safe. Opens and closes pipeline-sourced instance visits as the
    /// location changes.
    /// </summary>
    public async Task<PresenceEvent?> ApplyPresenceAsync(
        VrcxContext db, User user, PresenceKind kind, string? location, string? travelingToLocation, string? platform,
        DateTimeOffset now, CancellationToken ct)
    {
        var current = await GetPresenceAsync(db, user.Id, ct);
        location = CanonicalLocation(location);
        var (state, newLocation) = kind switch
        {
            PresenceKind.Online => (UserState.Online, location ?? "private"),
            PresenceKind.Active => (UserState.Active, "offline"),
            PresenceKind.Offline => (UserState.Offline, "offline"),
            _ => (UserState.Online, location ?? current.Location ?? "private"),
        };
        var traveling = string.IsNullOrEmpty(travelingToLocation) ? null : travelingToLocation;

        // As in userEventCoordinator, only a change of location makes a GPS row. A new
        // destination can arrive while the friend is still in the same private instance.
        if (current.PresenceChangedAt is not null && current.State == state && current.Location == newLocation)
        {
            var updated = current with
            {
                Platform = platform ?? current.Platform,
                TravelingToLocation = newLocation == "traveling" ? traveling ?? current.TravelingToLocation : traveling,
            };
            if (updated != current) db.Presence.Change(user.Id, current, updated);
            return null;
        }

        // "traveling" is not a place: remember where they were and wait for the arrival, like the
        // original does (it logs the move from the pre-travel location once the new one is known).
        // The friend list says "traveling" too, with no destination, for someone already online.
        if (newLocation == "traveling" && (kind == PresenceKind.Location || (kind == PresenceKind.Online && current.State == UserState.Online && current.PresenceChangedAt is not null)))
        {
            db.Presence.Change(user.Id, current, current with
            {
                LocationBeforeTraveling = current.Location != "traveling" ? current.Location : current.LocationBeforeTraveling,
                TravelingSince = current.Location != "traveling" ? now : current.TravelingSince,
                Location = "traveling",
                TravelingToLocation = traveling ?? (current.Location == "traveling" ? current.TravelingToLocation : null),
                PresenceChangedAt = now,
            });
            return null;
        }

        var previousState = current.PresenceChangedAt is null ? (UserState?)null : current.State;
        var previousLocation = current.PresenceChangedAt is null ? null : current.Location == "traveling" ? current.LocationBeforeTraveling : current.Location;
        var arrivedAtPrevious = current.LocationSince;
        var leftPreviousAt = current.Location == "traveling" && current.TravelingSince is { } travelingSince ? travelingSince : now;
        TimeSpan? durationAtPrevious = arrivedAtPrevious is { } since && previousLocation is not null && previousLocation != "offline"
            ? leftPreviousAt - since
            : null;
        if (durationAtPrevious < TimeSpan.Zero) durationAtPrevious = TimeSpan.Zero;

        // As in the original's userEventCoordinator, returning to the same place resumes
        // the stay without recording a move or counting time spent traveling.
        if (current.Location == "traveling" && previousState == UserState.Online && state == UserState.Online
            && previousLocation == newLocation && newLocation != "traveling")
        {
            db.Presence.Change(user.Id, current, current with
            {
                Location = newLocation,
                LocationSince = now - (durationAtPrevious ?? TimeSpan.Zero),
                LocationBeforeTraveling = null,
                TravelingSince = null,
                TravelingToLocation = null,
                Platform = platform ?? current.Platform,
                PresenceChangedAt = now,
            });
            return null;
        }

        var parsed = VrchatLocation.Parse(newLocation);
        Instance? instance = parsed.IsRealInstance ? await EnsureInstanceAsync(db, parsed, now, ct) : null;

        var presence = new PresenceEvent
        {
            UserId = user.Id,
            At = now,
            Kind = kind,
            Location = newLocation,
            PreviousLocation = previousLocation,
            TravelingToLocation = traveling,
            InstanceLocation = instance?.Location,
            Platform = platform ?? current.Platform,
            PreviousState = previousState,
            DurationAtPrevious = durationAtPrevious,
        };
        db.PresenceEvents.Add(presence);

        db.Presence.Change(user.Id, current, new UserPresence
        {
            State = state,
            Location = newLocation,
            TravelingToLocation = traveling,
            CurrentInstanceLocation = instance?.Location,
            LocationSince = previousLocation == newLocation ? current.LocationSince ?? now : now,
            Platform = platform ?? current.Platform,
            PresenceChangedAt = now,
            StateSince = previousState == state ? current.StateSince ?? current.PresenceChangedAt ?? now : now,
        });
        return presence;
    }

    // ---- worlds / avatars / instances ------------------------------------

    public async Task<World> UpsertWorldAsync(VrcxContext db, Vrc.World api, DateTimeOffset now, CancellationToken ct)
    {
        var world = await FindAsync(db, db.Worlds, api.Id, ct);
        if (world is null)
        {
            world = new World { Id = api.Id, Name = api.Name, FirstSeenAt = now };
            db.Worlds.Add(world);
        }
        await EnsureUserAsync(db, api.AuthorId, api.AuthorName, now, ct);
        // The original's sanitizeEntityJson on every world it applies.
        world.Name = VrchatText.ReplaceBioSymbols(api.Name);
        world.Description = VrchatText.ReplaceBioSymbolsOrNull(api.Description);
        world.AuthorId = api.AuthorId;
        world.AuthorName = api.AuthorName;
        world.Capacity = api.Capacity;
        world.RecommendedCapacity = api.RecommendedCapacity;
        world.ImageUrl = api.ImageUrl;
        world.ThumbnailImageUrl = api.ThumbnailImageUrl;
        world.ReleaseStatus = api.ReleaseStatus;
        world.Organization = api.Organization;
        world.Tags = api.Tags.ToArray();
        world.Version = api.Version;
        world.Visits = api.Visits;
        world.Favorites = api.Favorites;
        world.Featured = api.Featured;
        world.PreviewYoutubeId = api.PreviewYoutubeId;
        world.PublicationDate = api.PublicationDate;
        world.LabsPublicationDate = api.LabsPublicationDate;
        world.Platforms = BuildPlatforms(api.UnityPackages.Select(p => (p.Platform, p.Variant)));
        world.CreatedAt = api.CreatedAt;
        world.UpdatedAt = api.UpdatedAt;
        world.IsStub = false;
        world.FetchedAt = now;
        return world;
    }

    // The original's getAvailablePlatforms: only standard and security builds count, so an
    // impostor alone does not make content available on a platform.
    private static string[] BuildPlatforms(IEnumerable<(string Platform, string? Variant)> packages) =>
        packages.Where(p => string.IsNullOrEmpty(p.Variant) || p.Variant is "standard" or "security")
            .Select(p => p.Platform).Distinct().Order().ToArray();

    public async Task<World> EnsureWorldAsync(VrcxContext db, string worldId, string? name, DateTimeOffset now, CancellationToken ct)
    {
        var world = await FindAsync(db, db.Worlds, worldId, ct);
        if (world is not null)
        {
            if (world.IsStub && !string.IsNullOrEmpty(name) && world.Name != name) world.Name = name;
            return world;
        }
        world = new World { Id = worldId, Name = string.IsNullOrEmpty(name) ? worldId : name, IsStub = true, FirstSeenAt = now };
        db.Worlds.Add(world);
        return world;
    }

    public async Task<Avatar> UpsertAvatarAsync(VrcxContext db, Vrc.Avatar api, DateTimeOffset now, CancellationToken ct)
    {
        var avatar = await FindAsync(db, db.Avatars, api.Id, ct);
        if (avatar is null)
        {
            avatar = new Avatar { Id = api.Id, Name = api.Name, FirstSeenAt = now };
            db.Avatars.Add(avatar);
        }
        await EnsureUserAsync(db, api.AuthorId, api.AuthorName, now, ct);
        // The original's sanitizeEntityJson on every avatar it applies.
        avatar.Name = VrchatText.ReplaceBioSymbols(api.Name);
        avatar.Description = VrchatText.ReplaceBioSymbolsOrNull(api.Description);
        avatar.AuthorId = api.AuthorId;
        avatar.AuthorName = api.AuthorName;
        avatar.ImageUrl = api.ImageUrl;
        avatar.ThumbnailImageUrl = api.ThumbnailImageUrl;
        avatar.ReleaseStatus = api.ReleaseStatus;
        avatar.Tags = api.Tags.ToArray();
        avatar.Version = api.Version;
        avatar.Featured = api.Featured;
        avatar.PerformancePc = api.Performance?.Standalonewindows;
        avatar.PerformanceAndroid = api.Performance?.Android;
        avatar.PerformanceIos = api.Performance?.Ios;
        avatar.StylePrimary = api.Styles?.Primary;
        avatar.StyleSecondary = api.Styles?.Secondary;
        avatar.Platforms = BuildPlatforms(api.UnityPackages.Select(p => (p.Platform, p.Variant)));
        // The original's Impostor column: the last impostor package's version (upstream PR 1717).
        avatar.ImpostorVersion = api.UnityPackages.LastOrDefault(p => p.Variant == "impostor")?.ImpostorizerVersion;
        avatar.CreatedAt = api.CreatedAt;
        avatar.UpdatedAt = api.UpdatedAt;
        avatar.IsStub = false;
        avatar.FetchedAt = now;
        return avatar;
    }

    /// <summary>
    /// The account is wearing <paramref name="avatarId"/> as of <paramref name="now"/>. On a swap
    /// the time since the previous one went on is added to its avatar_usages row (the original's
    /// addAvatarWearTime), and the new one's row is touched.
    /// </summary>
    public async Task RecordAvatarWearAsync(VrcxContext db, Account account, string? avatarId, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(avatarId)) return;
        if (account.CurrentAvatarId == avatarId)
        {
            account.CurrentAvatarSince ??= now;
            return;
        }
        if (account.CurrentAvatarId is { } previous && account.CurrentAvatarSince is { } since)
        {
            var usage = await db.AvatarUsages.FindAsync([account.UserId, previous], ct);
            if (usage is not null)
            {
                usage.TimeSpent += now - since;
                usage.LastUsedAt = now;
            }
        }
        await EnsureAvatarAsync(db, avatarId, null, now, ct);
        var current = await db.AvatarUsages.FindAsync([account.UserId, avatarId], ct);
        if (current is null) db.AvatarUsages.Add(new AvatarUsage { OwnerUserId = account.UserId, AvatarId = avatarId, LastUsedAt = now, TimeSpent = TimeSpan.Zero });
        else current.LastUsedAt = now;
        account.CurrentAvatarId = avatarId;
        account.CurrentAvatarSince = now;
    }

    public async Task<Avatar> EnsureAvatarAsync(VrcxContext db, string avatarId, string? name, DateTimeOffset now, CancellationToken ct)
    {
        var avatar = await FindAsync(db, db.Avatars, avatarId, ct);
        if (avatar is not null) return avatar;
        avatar = new Avatar { Id = avatarId, Name = string.IsNullOrEmpty(name) ? avatarId : name, IsStub = true, FirstSeenAt = now };
        db.Avatars.Add(avatar);
        return avatar;
    }

    /// <summary>The instances row for a location tag, created from the tag alone if needed (world/owner/group stubs included).</summary>
    public async Task<Instance> EnsureInstanceAsync(VrcxContext db, VrchatLocation location, DateTimeOffset now, CancellationToken ct)
    {
        if (!location.IsRealInstance) throw new ArgumentException($"'{location.Tag}' is not an instance location", nameof(location));
        var instance = await FindAsync(db, db.Instances, location.InstanceLocation, ct);
        if (instance is not null) return instance;

        await EnsureWorldAsync(db, location.WorldId, null, now, ct);
        if (location.OwnerUserId is not null) await EnsureUserAsync(db, location.OwnerUserId, null, now, ct);
        if (location.GroupId is not null) await EnsureGroupAsync(db, location.GroupId, null, now, ct);

        instance = new Instance
        {
            Location = location.InstanceLocation,
            WorldId = location.WorldId,
            InstanceId = location.InstanceId,
            InstanceName = location.InstanceName,
            Type = VrcxEnums.ParseInstanceAccessType(location.AccessType),
            Region = location.Region,
            OwnerUserId = location.OwnerUserId,
            GroupId = location.GroupId,
            GroupAccessType = location.GroupAccessType,
            CanRequestInvite = location.CanRequestInvite,
            AgeGate = location.AgeGate,
            FirstSeenAt = now,
        };
        db.Instances.Add(instance);
        return instance;
    }

    public async Task<Instance> UpsertInstanceAsync(VrcxContext db, Vrc.Instance api, DateTimeOffset now, CancellationToken ct)
    {
        var instance = await EnsureInstanceAsync(db, VrchatLocation.Parse(api.Location), now, ct);
        if (api.World is not null) await UpsertWorldAsync(db, api.World, now, ct);
        instance.Type = VrcxEnums.ParseInstanceAccessType(api.Type);
        instance.Region = api.Region;
        instance.Name = api.Name;
        instance.DisplayName = VrchatText.ReplaceBioSymbolsOrNull(api.DisplayName);
        instance.Capacity = api.Capacity;
        instance.QueueEnabled = api.QueueEnabled;
        instance.Tags = api.Tags.ToArray();
        instance.Permanent = api.Permanent;
        instance.ClientNumber = api.ClientNumber;
        instance.ClosedAt = api.ClosedAt;
        instance.GroupAccessType ??= api.GroupAccessType;
        if (api.AgeGate is { } ageGate) instance.AgeGate = ageGate;
        var owner = api.OwnerIdString;
        if (owner is not null)
        {
            if (owner.StartsWith("grp_", StringComparison.Ordinal))
            {
                await EnsureGroupAsync(db, owner, null, now, ct);
                instance.GroupId = owner;
            }
            else
            {
                await EnsureUserAsync(db, owner, null, now, ct);
                instance.OwnerUserId = owner;
            }
        }
        instance.FetchedAt = now;

        if (api.Users is not null)
        {
            foreach (var occupant in api.Users)
            {
                await ApplyUserAsync(db, occupant.Id, now, new UserFields
                {
                    DisplayName = occupant.DisplayName,
                    Status = occupant.Status,
                    StatusDescription = occupant.StatusDescription,
                    Tags = occupant.Tags.ToArray(),
                    DeveloperType = occupant.DeveloperType,
                    CurrentAvatarImageUrl = occupant.CurrentAvatarImageUrl,
                    CurrentAvatarThumbnailImageUrl = occupant.CurrentAvatarThumbnailImageUrl,
                    ProfilePicOverride = occupant.ProfilePicOverride,
                    UserIcon = occupant.UserIcon,
                    IconUrl = occupant.IconUrl,
                }, ct);
            }
        }
        return instance;
    }

    // ---- groups -----------------------------------------------------------

    public async Task<Group> UpsertGroupAsync(VrcxContext db, Vrc.Group api, DateTimeOffset now, CancellationToken ct)
    {
        var group = await EnsureGroupAsync(db, api.Id, api.Name, now, ct);
        if (api.OwnerId is not null) await EnsureUserAsync(db, api.OwnerId, null, now, ct);
        // The original's sanitizeEntityJson on every group it applies: name, description and rules.
        group.Name = VrchatText.GroupName(api.Name);
        group.ShortCode = api.ShortCode;
        group.Discriminator = api.Discriminator;
        group.Description = VrchatText.ReplaceBioSymbolsOrNull(api.Description);
        group.IconUrl = api.IconUrl;
        group.BannerUrl = api.BannerUrl;
        group.OwnerUserId = api.OwnerId;
        group.Privacy = api.Privacy;
        group.JoinState = api.JoinState;
        group.Rules = VrchatText.ReplaceBioSymbolsOrNull(api.Rules);
        group.Links = api.Links.ToArray();
        group.Languages = api.Languages.ToArray();
        group.Tags = api.Tags.ToArray();
        group.Badges = api.Badges.ToArray();
        group.MemberCount = api.MemberCount;
        group.IsVerified = api.IsVerified;
        group.CreatedAt = api.CreatedAt;
        group.UpdatedAt = api.UpdatedAt;
        group.IsStub = false;
        group.FetchedAt = now;

        if (api.Roles is not null)
            foreach (var role in api.Roles) await UpsertGroupRoleAsync(db, api.Id, role, now, ct);

        if (api.MyMember is { UserId: not null } me)
        {
            await UpsertMembershipAsync(db, api.Id, me.UserId, new MembershipFields
            {
                MembershipId = me.Id,
                MembershipStatus = me.MembershipStatus ?? api.MembershipStatus ?? GroupMemberStatusValues.Member,
                Visibility = me.Visibility,
                IsRepresenting = me.IsRepresenting,
                ManagerNotes = me.ManagerNotes,
                JoinedAt = me.JoinedAt,
                BannedAt = me.BannedAt,
                RoleIds = me.RoleIds,
            }, now, ct);
        }
        return group;
    }

    public async Task<Group> EnsureGroupAsync(VrcxContext db, string groupId, string? name, DateTimeOffset now, CancellationToken ct)
    {
        var group = await FindAsync(db, db.Groups, groupId, ct);
        if (group is not null)
        {
            if (group.IsStub && !string.IsNullOrEmpty(name) && group.Name != name) group.Name = name;
            return group;
        }
        group = new Group { Id = groupId, Name = string.IsNullOrEmpty(name) ? groupId : name, IsStub = true, FirstSeenAt = now };
        db.Groups.Add(group);
        return group;
    }

    public async Task<GroupRole> UpsertGroupRoleAsync(VrcxContext db, string groupId, Vrc.GroupRole api, DateTimeOffset now, CancellationToken ct)
    {
        var role = await EnsureGroupRoleAsync(db, groupId, api.Id, ct);
        role.Name = VrchatText.ReplaceBioSymbols(api.Name);
        role.Description = VrchatText.ReplaceBioSymbolsOrNull(api.Description);
        role.IsSelfAssignable = api.IsSelfAssignable;
        role.IsManagementRole = api.IsManagementRole;
        role.IsAddedOnJoin = api.IsAddedOnJoin;
        role.DefaultRole = api.DefaultRole;
        role.RequiresTwoFactor = api.RequiresTwoFactor;
        role.RequiresPurchase = api.RequiresPurchase;
        role.Permissions = api.Permissions.ToArray();
        role.Order = api.Order;
        role.CreatedAt = api.CreatedAt;
        role.UpdatedAt = api.UpdatedAt;
        role.IsStub = false;
        role.FetchedAt = now;
        return role;
    }

    private static async Task<GroupRole> EnsureGroupRoleAsync(VrcxContext db, string groupId, string roleId, CancellationToken ct)
    {
        var role = await FindAsync(db, db.GroupRoles, roleId, ct);
        if (role is not null) return role;
        role = new GroupRole { Id = roleId, GroupId = groupId, Name = roleId, IsStub = true };
        db.GroupRoles.Add(role);
        return role;
    }

    public sealed record MembershipFields
    {
        public string? MembershipId { get; init; }
        public string MembershipStatus { get; init; } = GroupMemberStatusValues.Member;
        public string? Visibility { get; init; }
        public bool IsRepresenting { get; init; }
        public string? ManagerNotes { get; init; }
        public DateTimeOffset? JoinedAt { get; init; }
        public DateTimeOffset? BannedAt { get; init; }
        /// <summary>Null leaves the roles as they are (the endpoint did not say).</summary>
        public IReadOnlyList<string>? RoleIds { get; init; }
    }

    public async Task<GroupMember> UpsertMembershipAsync(VrcxContext db, string groupId, string userId, MembershipFields f, DateTimeOffset now, CancellationToken ct)
    {
        await EnsureGroupAsync(db, groupId, null, now, ct);
        await EnsureUserAsync(db, userId, null, now, ct);
        var member = db.Preloaded.Contains<GroupMember>(MembershipKey(groupId, userId))
            ? Tracked(db, db.GroupMembers, [groupId, userId])
            : await db.GroupMembers.Include(m => m.Roles).FirstOrDefaultAsync(m => m.GroupId == groupId && m.UserId == userId, ct)
                ?? db.GroupMembers.Local.FirstOrDefault(m => m.GroupId == groupId && m.UserId == userId);
        if (member is null)
        {
            member = new GroupMember { GroupId = groupId, UserId = userId, FirstSeenAt = now, FetchedAt = now };
            db.GroupMembers.Add(member);
        }
        member.MembershipId = f.MembershipId ?? member.MembershipId;
        member.MembershipStatus = f.MembershipStatus;
        member.Visibility = f.Visibility ?? member.Visibility;
        member.IsRepresenting = f.IsRepresenting;
        member.ManagerNotes = f.ManagerNotes ?? member.ManagerNotes;
        member.JoinedAt = f.JoinedAt ?? member.JoinedAt;
        member.BannedAt = f.BannedAt;
        member.LeftAt = null;
        member.FetchedAt = now;

        if (f.RoleIds is not null)
        {
            var wanted = f.RoleIds.ToHashSet(StringComparer.Ordinal);
            foreach (var existing in member.Roles.ToList())
            {
                if (!wanted.Remove(existing.RoleId)) db.GroupMemberRoles.Remove(existing);
            }
            foreach (var roleId in wanted)
            {
                await EnsureGroupRoleAsync(db, groupId, roleId, ct);
                member.Roles.Add(new GroupMemberRole { GroupId = groupId, UserId = userId, RoleId = roleId });
            }
        }
        return member;
    }

    /// <summary>The original's groupChange: a notice VRChat never sends, made locally when a group the account is in changes.</summary>
    public static Notification GroupChangeNotice(string accountId, string groupId, string groupName, string? iconUrl, string message, DateTimeOffset now) => new()
    {
        Id = $"vrcx_groupchange_{Guid.CreateVersion7():N}",
        OwnerUserId = accountId,
        Type = "groupChange",
        SenderUserId = null,
        SenderUsername = groupName,
        Message = message,
        ImageUrl = iconUrl,
        Link = $"group:{groupId}",
        Details = System.Text.Json.JsonSerializer.SerializeToDocument(new Dictionary<string, string?> { ["groupId"] = groupId, ["imageUrl"] = iconUrl }),
        CreatedAt = now,
        FetchedAt = now,
    };

    /// <summary>The file of VRChat's default robot avatar image (the original's getRobotUrl).</summary>
    public const string RobotAvatarFileId = "file_0e8c4e32-7444-44ea-ade4-313c010d4bae";

    public async Task UpsertGroupMemberAsync(VrcxContext db, Vrc.GroupMember api, DateTimeOffset now, CancellationToken ct)
    {
        if (api.User is not null) await EnsureUserAsync(db, api.User.Id, api.User.DisplayName, now, ct);
        await UpsertMembershipAsync(db, api.GroupId, api.UserId, new MembershipFields
        {
            MembershipId = api.Id,
            MembershipStatus = api.MembershipStatus ?? GroupMemberStatusValues.Member,
            Visibility = api.Visibility,
            IsRepresenting = api.IsRepresenting,
            ManagerNotes = api.ManagerNotes,
            JoinedAt = api.JoinedAt,
            BannedAt = api.BannedAt,
            RoleIds = api.RoleIds,
        }, now, ct);
    }

    /// <summary>
    /// GET users/{id}/groups: upserts every listed group + membership and marks the ones no longer listed
    /// as left, except those in stillMember: missing from the list while VRChat's group itself says the
    /// user is still in it (upstream #1455).
    /// </summary>
    public async Task SyncUserGroupsAsync(VrcxContext db, string userId, IReadOnlyList<LimitedUserGroup> groups, DateTimeOffset now, CancellationToken ct, IReadOnlySet<string>? stillMember = null)
    {
        HashSet<string> listed = [with(StringComparer.Ordinal)];
        await PreloadGroupsAsync(db, groups.Select(g => g.GroupId), ct);
        await PreloadUsersAsync(db, groups.Select(g => g.OwnerId).Append(userId), ct);
        await PreloadMembershipsAsync(db, userId, groups.Select(g => g.GroupId), ct);
        foreach (var g in groups)
        {
            listed.Add(g.GroupId);
            var group = await EnsureGroupAsync(db, g.GroupId, g.Name, now, ct);
            if (group.IsStub || group.FetchedAt is null)
            {
                group.Name = VrchatText.GroupName(g.Name);
                group.ShortCode = g.ShortCode;
                group.Discriminator = g.Discriminator;
                group.Description = VrchatText.ReplaceBioSymbolsOrNull(g.Description);
                group.IconUrl = g.IconUrl;
                group.BannerUrl = g.BannerUrl;
                group.OwnerUserId = g.OwnerId;
                group.Privacy = g.Privacy;
                group.MemberCount = g.MemberCount;
                if (g.OwnerId is not null) await EnsureUserAsync(db, g.OwnerId, null, now, ct);
                group.IsStub = false;
            }
            await UpsertMembershipAsync(db, g.GroupId, userId, new MembershipFields
            {
                MembershipId = g.Id,
                Visibility = g.MemberVisibility,
                IsRepresenting = g.IsRepresenting,
            }, now, ct);
        }

        var current = await db.GroupMembers.Where(m => m.UserId == userId && m.LeftAt == null).ToListAsync(ct);
        foreach (var membership in current)
        {
            if (!listed.Contains(membership.GroupId) && stillMember?.Contains(membership.GroupId) != true) membership.LeftAt = now;
        }
    }

    /// <summary>
    /// <see cref="SyncUserGroupsAsync"/> for the users/{id}/groups of somebody else, a stored user,
    /// asked for by an account at <paramref name="at"/>, in three statements whatever the number of
    /// groups: it writes at once, so the caller brings the transaction. An older answer never overwrites
    /// a newer one. A user who is an account of this server is left to that account's own sync,
    /// which also sees the groups they hide and compares them to tell what they left.
    /// </summary>
    public async Task SyncShownGroupsAsync(VrcxContext db, string accountId, string userId, IReadOnlyList<LimitedUserGroup> listed, DateTimeOffset at, CancellationToken ct)
    {
        var groups = listed.Where(g => !string.IsNullOrEmpty(g.GroupId)).DistinctBy(g => g.GroupId).ToArray();
        if (groups.Length > 0)
        {
            await StoreGroupSummariesAsync(db, groups, at, ct);
            await UpsertShownGroupsAsync(db, userId, groups, at, ct);
        }
        // What the answer listed was just given its time, so an older row is a group it no longer lists.
        await EndMissingMembershipsAsync(db, accountId, userId, null, at, ct);
    }

    private static async Task UpsertShownGroupsAsync(VrcxContext db, string userId, LimitedUserGroup[] groups, DateTimeOffset at, CancellationToken ct)
    {
        // is_representing is not taken from the list: it marks every group when the user represents none (upstream #1301).
        if (db.Database.IsSqlite())
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO group_members (group_id, user_id, membership_id, membership_status, visibility, is_representing, first_seen_at, fetched_at)
                SELECT group_id, {userId}, membership_id, {GroupMemberStatusValues.Member}, visibility, false, {at.UtcTicks}, {at.UtcTicks}
                FROM (SELECT value ->> '$.GroupId' AS group_id, value ->> '$.Id' AS membership_id,
                        value ->> '$.MemberVisibility' AS visibility
                    FROM json_each({System.Text.Json.JsonSerializer.Serialize(groups.Select(g => new { g.GroupId, g.Id, g.MemberVisibility }))})) AS m
                WHERE NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = {userId})
                ORDER BY group_id
                ON CONFLICT (group_id, user_id) DO UPDATE SET
                    membership_id = coalesce(excluded.membership_id, group_members.membership_id),
                    membership_status = excluded.membership_status,
                    visibility = coalesce(excluded.visibility, group_members.visibility),
                    left_at = NULL, fetched_at = excluded.fetched_at
                WHERE group_members.fetched_at <= excluded.fetched_at
                    AND (group_members.left_at IS NULL OR group_members.left_at <= excluded.fetched_at)
                """, ct);
        else
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO group_members (group_id, user_id, membership_id, membership_status, visibility, is_representing, first_seen_at, fetched_at)
                SELECT group_id, {userId}, membership_id, {GroupMemberStatusValues.Member}, visibility, false, {at}, {at}
                FROM unnest({groups.Select(g => g.GroupId).ToArray()}, {groups.Select(g => g.Id).ToArray()},
                            {groups.Select(g => g.MemberVisibility).ToArray()}) AS m(group_id, membership_id, visibility)
                WHERE NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = {userId})
                ORDER BY group_id
                ON CONFLICT (group_id, user_id) DO UPDATE SET
                    membership_id = coalesce(excluded.membership_id, group_members.membership_id),
                    membership_status = excluded.membership_status,
                    visibility = coalesce(excluded.visibility, group_members.visibility),
                    left_at = NULL, fetched_at = excluded.fetched_at
                WHERE group_members.fetched_at <= excluded.fetched_at
                    AND (group_members.left_at IS NULL OR group_members.left_at <= excluded.fetched_at)
                """, ct);
    }

    /// <summary>
    /// Marks as left what VRChat's answer to an account at <paramref name="at"/> did not have: the user's
    /// memberships, or only the one of <paramref name="groupId"/>. The rows are shared by the accounts of
    /// the server, and an answer says nothing of what VRChat would not show that account: a hidden
    /// membership, one shown to friends when it is not one, and a private group it is not in. Those stay
    /// for an account that can see them to end. Answers how many rows it ended.
    /// </summary>
    public async Task<int> EndMissingMembershipsAsync(VrcxContext db, string accountId, string userId, string? groupId, DateTimeOffset at, CancellationToken ct)
    {
        object timestamp = db.Database.IsSqlite() ? at.UtcTicks : at;
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE group_members AS m SET left_at = {timestamp}
            WHERE m.user_id = {userId} AND ({groupId ?? ""} = '' OR m.group_id = {groupId ?? ""})
                AND m.left_at IS NULL AND m.fetched_at < {timestamp}
                AND NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = {userId})
                AND m.visibility IS DISTINCT FROM 'hidden'
                AND (m.visibility IS DISTINCT FROM 'friends' OR EXISTS (SELECT 1 FROM friendships f
                    WHERE f.owner_user_id = {accountId} AND f.friend_user_id = {userId} AND f.ended_at IS NULL))
                AND (NOT EXISTS (SELECT 1 FROM groups g WHERE g.id = m.group_id AND g.privacy = 'private')
                    OR EXISTS (SELECT 1 FROM group_members mine WHERE mine.group_id = m.group_id AND mine.user_id = {accountId}
                        AND mine.left_at IS NULL AND mine.membership_status = {GroupMemberStatusValues.Member}))
            """, ct);
    }

    /// <summary>
    /// Marks a member an account just removed from a group as left, whatever they showed of it. An
    /// account of this server is left to its own sync, which tells it. Answers how many rows it ended.
    /// </summary>
    public async Task<int> EndRemovedMembershipAsync(VrcxContext db, string groupId, string userId, DateTimeOffset at, CancellationToken ct)
    {
        object timestamp = db.Database.IsSqlite() ? at.UtcTicks : at;
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE group_members SET left_at = {timestamp}
            WHERE group_id = {groupId} AND user_id = {userId} AND left_at IS NULL AND fetched_at <= {timestamp}
                AND NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = {userId})
            """, ct);
    }

    /// <summary>Stores what a group read says of the group itself, without which <see cref="SyncGroupMembersAsync"/> keeps none of its members.</summary>
    public Task StoreGroupSummaryAsync(VrcxContext db, Vrc.Group api, DateTimeOffset at, CancellationToken ct) =>
        StoreGroupSummariesAsync(db, [new LimitedUserGroup
        {
            GroupId = api.Id, Name = api.Name, ShortCode = api.ShortCode, Discriminator = api.Discriminator, Description = api.Description,
            IconUrl = api.IconUrl, BannerUrl = api.BannerUrl, Privacy = api.Privacy, MemberCount = api.MemberCount,
        }], at, ct);

    // One statement whatever the number of groups. It leaves fetched_at empty, so an account's own sync still reads the group in full.
    private static async Task StoreGroupSummariesAsync(VrcxContext db, IReadOnlyList<LimitedUserGroup> groups, DateTimeOffset at, CancellationToken ct)
    {
        // The converter that strips NULs does not see the parameters of raw SQL.
        static string? Text(string? value) => value is null ? null : NulStripping.Strip(value);
        // No row for the owner: this answer has only their id, and a stub would be one more user to fetch.
        // A group an account here is in keeps what its full read said, as in SyncUserGroupsAsync: the
        // account's sync compares with that to tell a rename. Nothing reads another group in full again,
        // so a later answer is the only news of its name and of whether it is private now.
        if (db.Database.IsSqlite())
        {
            var rows = System.Text.Json.JsonSerializer.Serialize(groups.Select(r => new
            {
                r.GroupId, Name = VrchatText.GroupName(r.Name) is { Length: > 0 } name ? name : r.GroupId,
                ShortCode = Text(r.ShortCode), Discriminator = Text(r.Discriminator),
                Description = VrchatText.ReplaceBioSymbolsOrNull(Text(r.Description)),
                IconUrl = Text(r.IconUrl), BannerUrl = Text(r.BannerUrl), Privacy = Text(r.Privacy), r.MemberCount,
            }));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO groups (id, name, short_code, discriminator, description, icon_url, banner_url, privacy, member_count, first_seen_at,
                    links, languages, tags, badges, is_verified, is_stub)
                SELECT id, name, short_code, discriminator, description, icon_url, banner_url, privacy, member_count, {at.UtcTicks},
                    '[]', '[]', '[]', '[]', false, false
                FROM (SELECT value ->> '$.GroupId' AS id, value ->> '$.Name' AS name,
                        value ->> '$.ShortCode' AS short_code, value ->> '$.Discriminator' AS discriminator,
                        value ->> '$.Description' AS description, value ->> '$.IconUrl' AS icon_url,
                        value ->> '$.BannerUrl' AS banner_url, value ->> '$.Privacy' AS privacy,
                        value ->> '$.MemberCount' AS member_count FROM json_each({rows})) AS g
                WHERE true
                ORDER BY id
                ON CONFLICT (id) DO UPDATE SET
                    name = CASE WHEN excluded.name = excluded.id THEN groups.name ELSE excluded.name END,
                    short_code = excluded.short_code, discriminator = excluded.discriminator,
                    description = excluded.description, icon_url = excluded.icon_url, banner_url = excluded.banner_url,
                    privacy = coalesce(excluded.privacy, groups.privacy), member_count = excluded.member_count, is_stub = false
                WHERE groups.is_stub OR groups.fetched_at IS NULL OR (groups.fetched_at < excluded.first_seen_at
                    AND NOT EXISTS (SELECT 1 FROM accounts a JOIN group_members own ON own.user_id = a.user_id
                        WHERE own.group_id = groups.id AND own.left_at IS NULL))
                """, ct);
            return;
        }
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO groups (id, name, short_code, discriminator, description, icon_url, banner_url, privacy, member_count, first_seen_at,
                links, languages, tags, badges, is_verified, is_stub)
            SELECT id, name, short_code, discriminator, description, icon_url, banner_url, privacy, member_count, {at},
                ARRAY[]::text[], ARRAY[]::text[], ARRAY[]::text[], ARRAY[]::text[], false, false
            FROM unnest({groups.Select(r => r.GroupId).ToArray()}, {groups.Select(r => VrchatText.GroupName(r.Name) is { Length: > 0 } name ? name : r.GroupId).ToArray()},
                        {groups.Select(r => Text(r.ShortCode)).ToArray()}, {groups.Select(r => Text(r.Discriminator)).ToArray()},
                        {groups.Select(r => VrchatText.ReplaceBioSymbolsOrNull(Text(r.Description))).ToArray()},
                        {groups.Select(r => Text(r.IconUrl)).ToArray()}, {groups.Select(r => Text(r.BannerUrl)).ToArray()},
                        {groups.Select(r => Text(r.Privacy)).ToArray()}, {groups.Select(r => r.MemberCount).ToArray()})
                AS g(id, name, short_code, discriminator, description, icon_url, banner_url, privacy, member_count)
            ORDER BY id
            ON CONFLICT (id) DO UPDATE SET
                name = CASE WHEN excluded.name = excluded.id THEN groups.name ELSE excluded.name END,
                short_code = excluded.short_code, discriminator = excluded.discriminator,
                description = excluded.description, icon_url = excluded.icon_url, banner_url = excluded.banner_url,
                privacy = coalesce(excluded.privacy, groups.privacy), member_count = excluded.member_count, is_stub = false
            WHERE groups.is_stub OR groups.fetched_at IS NULL OR (groups.fetched_at < excluded.first_seen_at
                AND NOT EXISTS (SELECT 1 FROM accounts a JOIN group_members own ON own.user_id = a.user_id
                    WHERE own.group_id = groups.id AND own.left_at IS NULL))
            """, ct);
    }

    /// <summary>
    /// Members of a group as VRChat listed them to an account at <paramref name="at"/>, in one statement;
    /// answers how many rows it wrote. Only people already stored are kept, and a new row only for a
    /// membership the account would see on their profile: a group's moderators are shown hidden ones
    /// too, which only correct a row there is. A group whose privacy is not known (never seen, or a stub)
    /// stores nothing. A page is not the whole list, so nobody is marked as left. An older answer and an
    /// account of this server are treated as in <see cref="SyncShownGroupsAsync"/>.
    /// </summary>
    public async Task<int> SyncGroupMembersAsync(VrcxContext db, string accountId, string groupId, IReadOnlyList<Vrc.GroupMember> listed, DateTimeOffset at, CancellationToken ct)
    {
        var members = listed.Where(m => !string.IsNullOrEmpty(m.UserId)).DistinctBy(m => m.UserId).ToArray();
        if (members.Length == 0) return 0;
        return await UpsertGroupMembersAsync(db, accountId, groupId, members, at, ct);
    }

    private static async Task<int> UpsertGroupMembersAsync(VrcxContext db, string accountId, string groupId, Vrc.GroupMember[] members, DateTimeOffset at, CancellationToken ct)
    {
        if (db.Database.IsSqlite())
        {
            var rows = System.Text.Json.JsonSerializer.Serialize(members.Select(m => new
            {
                m.UserId, m.Id, Status = m.MembershipStatus ?? GroupMemberStatusValues.Member, m.Visibility,
            }));
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO group_members (group_id, user_id, membership_id, membership_status, visibility, is_representing, first_seen_at, fetched_at)
                SELECT {groupId}, m.user_id, m.membership_id, m.membership_status, m.visibility, false, {at.UtcTicks}, {at.UtcTicks}
                FROM (SELECT value ->> '$.UserId' AS user_id, value ->> '$.Id' AS membership_id,
                        value ->> '$.Status' AS membership_status, value ->> '$.Visibility' AS visibility
                    FROM json_each({rows})) AS m
                JOIN users ON users.id = m.user_id
                WHERE EXISTS (SELECT 1 FROM groups WHERE groups.id = {groupId} AND NOT groups.is_stub)
                    AND NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = m.user_id)
                    AND (EXISTS (SELECT 1 FROM group_members known WHERE known.group_id = {groupId} AND known.user_id = m.user_id)
                        OR (m.membership_status = {GroupMemberStatusValues.Member} AND (m.visibility = 'visible' OR (m.visibility = 'friends'
                            AND EXISTS (SELECT 1 FROM friendships f WHERE f.owner_user_id = {accountId} AND f.friend_user_id = m.user_id AND f.ended_at IS NULL)))))
                ORDER BY m.user_id
                ON CONFLICT (group_id, user_id) DO UPDATE SET
                    membership_id = coalesce(excluded.membership_id, group_members.membership_id),
                    membership_status = excluded.membership_status,
                    visibility = coalesce(excluded.visibility, group_members.visibility),
                    left_at = NULL, fetched_at = excluded.fetched_at
                WHERE group_members.fetched_at <= excluded.fetched_at
                    AND (group_members.left_at IS NULL OR group_members.left_at <= excluded.fetched_at)
                """, ct);
        }
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO group_members (group_id, user_id, membership_id, membership_status, visibility, is_representing, first_seen_at, fetched_at)
            SELECT {groupId}, m.user_id, m.membership_id, m.membership_status, m.visibility, false, {at}, {at}
            FROM unnest({members.Select(m => m.UserId).ToArray()}, {members.Select(m => m.Id).ToArray()},
                        {members.Select(m => m.MembershipStatus ?? GroupMemberStatusValues.Member).ToArray()},
                        {members.Select(m => m.Visibility).ToArray()}) AS m(user_id, membership_id, membership_status, visibility)
            JOIN users ON users.id = m.user_id
            WHERE EXISTS (SELECT 1 FROM groups WHERE groups.id = {groupId} AND NOT groups.is_stub)
                AND NOT EXISTS (SELECT 1 FROM accounts WHERE accounts.user_id = m.user_id)
                AND (EXISTS (SELECT 1 FROM group_members known WHERE known.group_id = {groupId} AND known.user_id = m.user_id)
                    OR (m.membership_status = {GroupMemberStatusValues.Member} AND (m.visibility = 'visible' OR (m.visibility = 'friends'
                        AND EXISTS (SELECT 1 FROM friendships f WHERE f.owner_user_id = {accountId} AND f.friend_user_id = m.user_id AND f.ended_at IS NULL)))))
            ORDER BY m.user_id
            ON CONFLICT (group_id, user_id) DO UPDATE SET
                membership_id = coalesce(excluded.membership_id, group_members.membership_id),
                membership_status = excluded.membership_status,
                visibility = coalesce(excluded.visibility, group_members.visibility),
                left_at = NULL, fetched_at = excluded.fetched_at
            WHERE group_members.fetched_at <= excluded.fetched_at
                AND (group_members.left_at IS NULL OR group_members.left_at <= excluded.fetched_at)
            """, ct);
    }

    // ---- friends ----------------------------------------------------------

    // Confirmed: the open friendships the list (or stillFriends) confirmed. Their last_confirmed_at is
    // the caller's to set, in one statement after saving, rather than one UPDATE per friend in the save.
    public sealed record FriendSyncResult(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<long> Confirmed);

    // The friendship methods below are called through Features/Friends/FriendWriter, which is what
    // announces the change to the friends topic; call that, not these.

    /// <summary>
    /// Diffs a complete friend list against the account's open friendships:
    /// new ids get a friendship with the next friend number, missing ids get
    /// their friendship ended unless <paramref name="stillFriends"/> says the
    /// list just missed them. Presence is applied from the current user's
    /// online/active id lists (the list endpoint has no state field).
    /// The list took a while to fetch, and the pipeline kept reporting meanwhile: what changed
    /// after <paramref name="fetchStarted"/> is newer than the list and is left as it is. An online
    /// friend the list calls offline or active goes to <paramref name="holdOffline"/> first, the
    /// original's pending offline, and is only written here when that says no.
    /// </summary>
    public async Task<FriendSyncResult> SyncFriendsAsync(
        VrcxContext db, string ownerId, CurrentUser me, IReadOnlyList<LimitedUserFriend> friends, IReadOnlySet<string> stillFriends, DateTimeOffset now, CancellationToken ct,
        DateTimeOffset? fetchStarted = null, Func<string, PresenceKind, string?, Task<bool>>? holdOffline = null, bool firstSync = false)
    {
        var online = me.OnlineFriends.ToHashSet(StringComparer.Ordinal);
        var active = me.ActiveFriends.ToHashSet(StringComparer.Ordinal);

        var open = await db.Friendships.Where(f => f.OwnerUserId == ownerId && f.EndedAt == null).ToDictionaryAsync(f => f.FriendUserId, ct);
        var highestNumber = await db.Friendships.Where(f => f.OwnerUserId == ownerId).Select(f => (int?)f.FriendNumber).MaxAsync(ct);
        var nextNumber = highestNumber ?? 0;
        // The original's tryApplyFriendOrder uses the account's friend ids, since the pages group
        // online friends first. Keep any imported history and append ids seen only on the pages.
        Dictionary<string, int>? initialNumbers = null;
        if (firstSync && highestNumber is null)
        {
            initialNumbers = new(StringComparer.Ordinal);
            foreach (var id in me.Friends)
                initialNumbers.TryAdd(id, ++nextNumber);
        }

        // A friend-delete that arrived while the list was being read: the list still has them.
        var justEnded = fetchStarted is { } started
            ? (await db.Friendships.Where(f => f.OwnerUserId == ownerId && f.EndedAt != null && f.EndedAt > started).Select(f => f.FriendUserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal)
            : [];

        await PreloadPresenceAsync(db, friends.Select(f => f.Id).ToArray(), ct);
        await PreloadUsersAsync(db, friends.Select(f => f.Id), ct);
        await PreloadLocationsAsync(db, friends.Select(f => f.Location), ct);

        var added = new List<string>();
        var confirmed = new List<long>();
        foreach (var friend in friends)
        {
            var user = await UpsertFriendAsync(db, friend, now, ct);
            var kind = online.Contains(friend.Id) ? PresenceKind.Online : active.Contains(friend.Id) ? PresenceKind.Active : PresenceKind.Offline;
            var current = await GetPresenceAsync(db, user.Id, ct);
            var newer = fetchStarted is not null && current.PresenceChangedAt > fetchStarted;
            var leaving = kind != PresenceKind.Online && current.State == UserState.Online && current.PresenceChangedAt is not null;
            if (!newer && !(leaving && holdOffline is not null && await holdOffline(user.Id, kind, friend.Platform)))
                await ApplyPresenceAsync(db, user, kind, friend.Location, null, friend.Platform, now, ct);

            if (open.Remove(friend.Id, out var friendship))
            {
                confirmed.Add(friendship.Id);
                continue;
            }
            if (justEnded.Contains(friend.Id)) continue;
            db.Friendships.Add(new Friendship
            {
                OwnerUserId = ownerId,
                FriendUserId = friend.Id,
                FriendNumber = initialNumbers is not null && initialNumbers.TryGetValue(friend.Id, out var number) ? number : ++nextNumber,
                StartedAt = now,
                LastConfirmedAt = now,
            });
            added.Add(friend.Id);
        }

        var removed = new List<string>();
        foreach (var (friendId, friendship) in open)
        {
            if (stillFriends.Contains(friendId))
            {
                confirmed.Add(friendship.Id);
                continue;
            }
            friendship.EndedAt = now;
            removed.Add(friendId);
        }

        if (added.Count > 0 || removed.Count > 0)
            logger.LogInformation("Friend sync for {Owner}: +{Added} -{Removed}", ownerId, added.Count, removed.Count);
        return new FriendSyncResult(added, removed, confirmed);
    }

    /// <summary>friend-add from the pipeline: opens a friendship if none is open. Returns it, or null when one was already open.</summary>
    public async Task<Friendship?> AddFriendAsync(VrcxContext db, string ownerId, string friendId, DateTimeOffset now, CancellationToken ct)
    {
        await EnsureUserAsync(db, friendId, null, now, ct);
        var exists = await db.Friendships.AnyAsync(f => f.OwnerUserId == ownerId && f.FriendUserId == friendId && f.EndedAt == null, ct);
        if (exists) return null;
        var nextNumber = await db.Friendships.Where(f => f.OwnerUserId == ownerId).Select(f => (int?)f.FriendNumber).MaxAsync(ct) ?? 0;
        var friendship = new Friendship
        {
            OwnerUserId = ownerId, FriendUserId = friendId, FriendNumber = nextNumber + 1, StartedAt = now, LastConfirmedAt = now,
        };
        db.Friendships.Add(friendship);
        return friendship;
    }

    /// <summary>friend-delete from the pipeline: ends the open friendship. Returns it, or null when none was open.</summary>
    public async Task<Friendship?> RemoveFriendAsync(VrcxContext db, string ownerId, string friendId, DateTimeOffset now, CancellationToken ct)
    {
        var friendship = await db.Friendships.FirstOrDefaultAsync(f => f.OwnerUserId == ownerId && f.FriendUserId == friendId && f.EndedAt == null, ct);
        friendship?.EndedAt = now;
        return friendship;
    }

    // ---- notifications ----------------------------------------------------

    /// <summary>What the two shapes of a notification store alike: the row, found or new, with its sender known and its type as VRChat has it now.</summary>
    private async Task<Notification> NotificationRowAsync(
        VrcxContext db, string ownerId, string id, string type, int version, DateTimeOffset? createdAt, string? senderUserId, string? senderUsername, DateTimeOffset now, CancellationToken ct)
    {
        var row = db.Preloaded.Contains<Notification>(NotificationKey(ownerId, id))
            ? Tracked(db, db.Notifications, [ownerId, id])
            : await db.Notifications.FindAsync([ownerId, id], ct);
        if (row is null)
        {
            row = new Notification { Id = id, OwnerUserId = ownerId, Type = type, Version = version, CreatedAt = createdAt ?? now };
            db.Notifications.Add(row);
        }
        if (!string.IsNullOrEmpty(senderUserId))
        {
            await EnsureUserAsync(db, senderUserId, senderUsername, now, ct);
            row.SenderUserId = senderUserId;
        }
        row.Type = type;
        row.SenderUsername = senderUsername;
        row.FetchedAt = now;
        return row;
    }

    public async Task<Notification> UpsertNotificationAsync(VrcxContext db, string ownerId, Vrc.Notification api, DateTimeOffset now, CancellationToken ct)
    {
        var row = await NotificationRowAsync(db, ownerId, api.Id, api.Type, 1, api.CreatedAt, api.SenderUserId, api.SenderUsername, now, ct);
        row.ReceiverUserId = api.ReceiverUserId;
        // The original's sanitizeNotificationJson.
        row.Message = VrchatText.ReplaceBioSymbols(api.Message);
        row.Details = ToDocument(api.Details) ?? row.Details;
        row.Seen = api.Seen;
        return row;
    }

    public async Task<Notification> UpsertNotificationAsync(VrcxContext db, string ownerId, NotificationV2 api, DateTimeOffset now, CancellationToken ct)
    {
        var row = await NotificationRowAsync(db, ownerId, api.Id, api.Type, 2, api.CreatedAt, api.SenderUserId, api.SenderUsername, now, ct);
        row.ReceiverUserId = api.ReceiverUserId;
        row.Title = VrchatText.ReplaceBioSymbolsOrNull(api.Title);
        row.Message = VrchatText.ReplaceBioSymbols(api.Message);
        row.ImageUrl = api.ImageUrl;
        row.Link = api.Link;
        row.LinkText = api.LinkText;
        row.Details = ToDocument(api.Data) ?? row.Details;
        row.V2Details = ToDocument(api.Details) ?? row.V2Details;
        row.Responses = api.Responses is null ? row.Responses : System.Text.Json.JsonSerializer.SerializeToDocument(api.Responses, VrchatJson.Options);
        row.Seen = api.Seen;
        row.UpdatedAt = api.UpdatedAt;
        row.ExpiresAt = api.ExpiresAt;
        return row;
    }

    public async Task MarkNotificationAsync(VrcxContext db, string ownerId, string notificationId, bool? seen, bool? hidden, CancellationToken ct)
    {
        var row = await db.Notifications.FindAsync([ownerId, notificationId], ct);
        if (row is null) return;
        if (seen is { } s) row.Seen = s;
        if (hidden is { } h) row.Hidden = h;
    }

    private static System.Text.Json.JsonDocument? ToDocument(System.Text.Json.JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null) return null;
        // VRChat occasionally double-encodes details as a JSON string.
        if (element.Value.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var text = element.Value.GetString();
            if (!string.IsNullOrEmpty(text) && text[0] is '{' or '[')
            {
                try { return System.Text.Json.JsonDocument.Parse(text); }
                catch (System.Text.Json.JsonException) { /* fall through: keep it as the string it is */ }
            }
        }
        return System.Text.Json.JsonDocument.Parse(element.Value.GetRawText());
    }

    // ---- favorites / moderations / notes ----------------------------------

    /// <summary>Makes sure the row a favorite points at exists, so it has a name to show.</summary>
    public async Task EnsureFavoriteTargetAsync(VrcxContext db, FavoriteType type, string targetId, DateTimeOffset now, CancellationToken ct)
    {
        switch (type)
        {
            case FavoriteType.Friend: await EnsureUserAsync(db, targetId, null, now, ct); break;
            case FavoriteType.World: await EnsureWorldAsync(db, targetId, null, now, ct); break;
            case FavoriteType.Avatar: await EnsureAvatarAsync(db, targetId, null, now, ct); break;
        }
    }

    private static async Task PreloadFavoriteTargetsAsync(VrcxContext db, IEnumerable<(FavoriteType? Type, string Id)> targets, CancellationToken ct)
    {
        var list = targets.ToList();
        await PreloadUsersAsync(db, list.Where(t => t.Type == FavoriteType.Friend).Select(t => t.Id), ct);
        await PreloadWorldsAsync(db, list.Where(t => t.Type == FavoriteType.World).Select(t => t.Id), ct);
        await PreloadAvatarsAsync(db, list.Where(t => t.Type == FavoriteType.Avatar).Select(t => t.Id), ct);
    }

    /// <summary>The group a favorite is in: its first tag, as the original's applyFavorite reads it (<c>ref.tags[0]</c>).</summary>
    private static string? FavoriteGroupName(Vrc.Favorite favorite) => favorite.Tags.Count > 0 ? favorite.Tags[0] : null;

    /// <summary>Stores one favorite VRChat just accepted, without waiting for the next full sync.</summary>
    public async Task UpsertFavoriteAsync(VrcxContext db, string ownerId, Vrc.Favorite favorite, DateTimeOffset now, CancellationToken ct)
    {
        if (VrcxEnums.TryParseFavoriteType(favorite.Type) is not { } type) return;
        await EnsureFavoriteTargetAsync(db, type, favorite.FavoriteId, now, ct);
        var row = await db.Favorites.FirstOrDefaultAsync(f => f.OwnerUserId == ownerId && f.Type == type && f.TargetId == favorite.FavoriteId, ct);
        if (row is null)
        {
            row = new Favorite { Id = favorite.Id, OwnerUserId = ownerId, Type = type, TargetId = favorite.FavoriteId, FirstSeenAt = now };
            db.Favorites.Add(row);
        }
        row.GroupName = FavoriteGroupName(favorite);
        row.FetchedAt = now;
    }

    public async Task SyncFavoritesAsync(
        VrcxContext db, string ownerId, IReadOnlyList<Vrc.FavoriteGroup> groups, IReadOnlyList<Vrc.Favorite> favorites, DateTimeOffset now, CancellationToken ct)
    {
        var existingGroups = await db.FavoriteGroups.Where(g => g.OwnerUserId == ownerId).ToDictionaryAsync(g => g.Id, ct);
        foreach (var g in groups)
        {
            if (!existingGroups.Remove(g.Id, out var row))
            {
                row = new FavoriteGroup { Id = g.Id, OwnerUserId = ownerId, Type = g.Type, Name = g.Name };
                db.FavoriteGroups.Add(row);
            }
            row.Type = g.Type;
            row.Name = g.Name;
            row.DisplayName = g.DisplayName;
            row.Visibility = g.Visibility;
            row.FetchedAt = now;
        }
        db.FavoriteGroups.RemoveRange(existingGroups.Values);

        var existing = await db.Favorites.Where(f => f.OwnerUserId == ownerId).ToDictionaryAsync(f => f.Id, ct);
        await PreloadFavoriteTargetsAsync(db, favorites.Select(f => (VrcxEnums.TryParseFavoriteType(f.Type), f.FavoriteId)), ct);
        // As in favoriteCoordinator, keep the order across pages even for already known IDs.
        for (var position = 0; position < favorites.Count; position++)
        {
            var f = favorites[position];
            if (VrcxEnums.TryParseFavoriteType(f.Type) is not { } type)
            {
                logger.LogWarning("Skipping favorite {Id} of unknown type '{Type}'", f.Id, f.Type);
                continue;
            }
            await EnsureFavoriteTargetAsync(db, type, f.FavoriteId, now, ct);
            if (!existing.Remove(f.Id, out var row))
            {
                row = new Favorite { Id = f.Id, OwnerUserId = ownerId, Type = type, TargetId = f.FavoriteId, FirstSeenAt = now };
                db.Favorites.Add(row);
            }
            row.Type = type;
            row.TargetId = f.FavoriteId;
            row.SortOrder = position;
            row.GroupName = FavoriteGroupName(f);
            row.FetchedAt = now;
        }
        db.Favorites.RemoveRange(existing.Values);
    }

    public async Task SyncPlayerModerationsAsync(VrcxContext db, string ownerId, IReadOnlyList<Vrc.PlayerModeration> moderations, DateTimeOffset now, CancellationToken ct)
    {
        var existing = await db.PlayerModerations.Where(m => m.OwnerUserId == ownerId).ToDictionaryAsync(m => m.Id, ct);
        await PreloadUsersAsync(db, moderations.Select(m => m.TargetUserId), ct);
        foreach (var m in moderations)
        {
            existing.Remove(m.Id, out var row);
            await StorePlayerModerationAsync(db, ownerId, m, row, now, ct);
        }
        db.PlayerModerations.RemoveRange(existing.Values);
    }

    /// <summary>
    /// Stores one moderation VRChat just accepted, without waiting for the next full sync: the
    /// original's applyPlayerModeration, which handleSendPlayerModeration runs on the answer. The
    /// moderated user gets a row by reference when the server has never stored them, as in the sync.
    /// </summary>
    public async Task UpsertPlayerModerationAsync(VrcxContext db, string ownerId, Vrc.PlayerModeration moderation, DateTimeOffset now, CancellationToken ct) =>
        await StorePlayerModerationAsync(db, ownerId, moderation, await db.PlayerModerations.FirstOrDefaultAsync(m => m.Id == moderation.Id, ct), now, ct);

    private async Task StorePlayerModerationAsync(VrcxContext db, string ownerId, Vrc.PlayerModeration moderation, PlayerModeration? row, DateTimeOffset now, CancellationToken ct)
    {
        await EnsureUserAsync(db, moderation.TargetUserId, moderation.TargetDisplayName, now, ct);
        if (row is null)
        {
            row = new PlayerModeration { Id = moderation.Id, OwnerUserId = ownerId, TargetUserId = moderation.TargetUserId, Type = moderation.Type };
            db.PlayerModerations.Add(row);
        }
        row.TargetUserId = moderation.TargetUserId;
        row.Type = moderation.Type;
        row.CreatedAt = moderation.Created;
        row.FetchedAt = now;
    }

    /// <summary>
    /// The original's checkNote: a user object carries the account's note on them. An emptied note
    /// is deleted and a changed one updated. True when it is a note not stored yet, which needs
    /// VRChat's notes read again for its id.
    /// </summary>
    public async Task<bool> ApplySeenNoteAsync(VrcxContext db, string ownerId, string targetUserId, string? note, DateTimeOffset now, CancellationToken ct)
    {
        if (note is null) return false;
        var row = await db.UserNotes.FirstOrDefaultAsync(n => n.OwnerUserId == ownerId && n.TargetUserId == targetUserId, ct);
        if (note.Length == 0)
        {
            if (row is not null) db.UserNotes.Remove(row);
            return false;
        }
        if (row is null) return true;
        var text = VrchatText.ReplaceBioSymbols(note);
        if (row.Note != text)
        {
            row.Note = text;
            row.FetchedAt = now;
        }
        return false;
    }

    /// <summary>Stores VRChat's notes. A full list also drops the stored notes it no longer has; a page only adds and updates.</summary>
    public async Task SyncUserNotesAsync(VrcxContext db, string ownerId, IReadOnlyList<Vrc.UserNote> notes, DateTimeOffset now, CancellationToken ct, bool complete = true)
    {
        var existing = await db.UserNotes.Where(n => n.OwnerUserId == ownerId).ToDictionaryAsync(n => n.Id, ct);
        await PreloadUsersAsync(db, notes.Select(n => n.TargetUserId), ct);
        foreach (var n in notes)
        {
            await EnsureUserAsync(db, n.TargetUserId, null, now, ct);
            if (!existing.Remove(n.Id, out var row))
            {
                row = new UserNote { Id = n.Id, OwnerUserId = ownerId, TargetUserId = n.TargetUserId };
                db.UserNotes.Add(row);
            }
            row.TargetUserId = n.TargetUserId;
            row.Note = VrchatText.ReplaceBioSymbols(n.Note);
            row.CreatedAt = n.CreatedAt;
            row.FetchedAt = now;
        }
        if (complete) db.UserNotes.RemoveRange(existing.Values);
    }
}
