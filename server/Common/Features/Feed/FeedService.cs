using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Locations;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Feed;

/// <summary>One row of the feed: the original's feed_* tables unioned, newest first.</summary>
public sealed class FeedEntry
{
    /// <summary>GPS, Online, Offline, Status, Avatar, Bio.</summary>
    public required string Type { get; init; }
    /// <summary>"GPS:812": ids are per source table, so a row is named by its type and id. What a live copy of the feed keys its rows by.</summary>
    public string Key => $"{Type}:{RowId}";
    public required long RowId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string UserId { get; init; }
    public required string DisplayName { get; init; }

    // GPS / Online / Offline
    public string? Location { get; init; }
    public string? WorldName { get; init; }
    public string? GroupName { get; init; }
    public string? PreviousLocation { get; init; }
    public string? PreviousWorldName { get; init; }
    /// <summary>Milliseconds spent at the previous location (GPS) or at Location (Offline).</summary>
    public long? Time { get; init; }

    // Status
    public string? Status { get; init; }
    public string? StatusDescription { get; init; }
    public string? PreviousStatus { get; init; }
    public string? PreviousStatusDescription { get; init; }

    // Bio
    public string? Bio { get; init; }
    public string? PreviousBio { get; init; }
    public string[]? BioLinks { get; init; }
    public string[]? PreviousBioLinks { get; init; }

    // Avatar
    public string? OwnerId { get; set; }
    public string? PreviousOwnerId { get; set; }
    public string? AvatarName { get; set; }
    public string? PreviousAvatarName { get; set; }
    public string? CurrentAvatarImageUrl { get; init; }
    public string? CurrentAvatarThumbnailImageUrl { get; init; }
    public string? PreviousCurrentAvatarImageUrl { get; init; }
    public string? PreviousCurrentAvatarThumbnailImageUrl { get; init; }

    /// <summary>
    /// The user is one of the account's favorite friends now (the Favorite Friends Groups setting
    /// applied, as the vip filter does), so a page can apply that filter to rows it holds. Set once
    /// the rows are chosen, not by the source queries.
    /// </summary>
    public bool IsFavorite { get; set; }
}

public sealed class FeedQuery
{
    /// <summary>Subset of GPS, Online, Offline, Status, Avatar, Bio; empty = all.</summary>
    public IReadOnlyCollection<string> Types { get; init; } = [];
    public string Search { get; init; } = "";
    /// <summary>Only favorite friends.</summary>
    public bool Vip { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Limit { get; init; } = 500;
    /// <summary>Only this user's rows.</summary>
    public string? UserId { get; init; }
    /// <summary>
    /// None of these users' rows: the original's excluded users (feedTable.excludedUserIds, upstream
    /// b948a39d). At most <see cref="FeedService.MaxExcludedUsers"/> are read; the rest are ignored.
    /// </summary>
    public IReadOnlyCollection<string> ExcludeUserIds { get; init; } = [];
    /// <summary>Only the rows that come after this one in the feed's order: where a page continues, however deep it is.</summary>
    public FeedCursor? After { get; init; }
    /// <summary>
    /// Only the rows with these keys (<see cref="FeedEntry.Key"/>), those that are still in the feed:
    /// what a live copy of it reads again for the rows that changed. The other filters still apply, and
    /// <see cref="Limit"/> does not (the keys are the bound). Keys that name no row of the feed return nothing.
    /// </summary>
    public IReadOnlyCollection<string>? Keys { get; init; }
}

/// <summary>
/// A place in the feed: a row's time, its id and which table it is from. The feed is ordered by
/// those three, newest first, so the rows after a cursor are the same whatever was read before
/// and a page deep into the feed costs what the first page costs. As text it is opaque to callers.
/// </summary>
public sealed record FeedCursor(DateTimeOffset At, long RowId, int Source)
{
    public static FeedCursor Of(FeedEntry row) => new(row.CreatedAt, row.RowId, FeedService.SourceOf(row.Type));

    public string Text => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{At.UtcTicks}.{RowId}.{Source}");

    public static FeedCursor? Parse(string? text)
    {
        var parts = (text ?? "").Trim().Split('.');
        return parts.Length == 3
               && long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var ticks) && ticks >= 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks
               && long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var id)
               && int.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var source)
            ? new FeedCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id, source)
            : null;
    }

    /// <summary>
    /// The highest id a row of the table <paramref name="source"/> may have at the cursor's own
    /// instant and still come after it: ids are per table, so two tables can hold the same one.
    /// </summary>
    internal long IdBelow(int source) => source < Source ? RowId + 1 : RowId;
}

/// <summary>
/// The original kept five feed tables per account and unioned them; here the same rows come
/// from presence_events, user_status_changes, user_bio_changes and user_avatar_changes,
/// restricted to the account's friends (past or present, like rows that were written while
/// they were friends). Each source is queried with the same limit and the merge happens here.
/// </summary>
public sealed class FeedService(IDbContextFactory<VrcxContext> dbFactory)
{
    public static readonly string[] AllTypes = ["GPS", "Online", "Offline", "Status", "Avatar", "Bio"];

    private const int PresenceSource = 3, StatusSource = 2, BioSource = 1, AvatarSource = 0;

    /// <summary>
    /// The most users the feed leaves out. The original has no cap; the list travels in the query
    /// string here, so it is bounded, and the client's picker stops at the same number.
    /// </summary>
    public const int MaxExcludedUsers = 500;

    /// <summary>Which table a feed type's rows are in: what orders two rows with the same time and id.</summary>
    public static int SourceOf(string type) => type switch { "Status" => StatusSource, "Bio" => BioSource, "Avatar" => AvatarSource, _ => PresenceSource };

    /// <summary>
    /// The feed types in a comma separated list, as GET feed and search_feed take them, in any case and
    /// handed back by their own names. Names that are not feed types are dropped; none means all.
    /// </summary>
    public static string[] ParseTypes(string? types) =>
        (types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => AllTypes.FirstOrDefault(a => string.Equals(a, t, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().Distinct().ToArray();

    /// <summary>The user ids in a comma separated list, as GET feed's exclude takes them: usr_ ids only, each once, at most <see cref="MaxExcludedUsers"/>.</summary>
    public static string[] ParseUserIds(string? ids) =>
        (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => id.StartsWith("usr_", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(MaxExcludedUsers).ToArray();

    /// <summary>The type and row id a key names ("GPS:812"); null when it is not one.</summary>
    public static (string Type, long RowId)? ParseKey(string key)
    {
        var colon = key.IndexOf(':');
        if (colon <= 0) return null;
        var type = AllTypes.FirstOrDefault(t => string.Equals(t, key[..colon], StringComparison.Ordinal));
        return type is not null && long.TryParse(key[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? (type, id) : null;
    }

    public async Task<IReadOnlyList<FeedEntry>> QueryAsync(string accountId, FeedQuery query, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var types = query.Types.Count == 0 ? AllTypes : query.Types.ToArray();
        // The client's Search Limit Returns setting goes up to 100000 (the original's SEARCH_LIMIT_MAX).
        var limit = Math.Clamp(query.Limit, 1, 100_000);

        // A read by key asks each source only for the ids its keys name, and only for the types they name.
        HashSet<string>? wanted = null;
        long[] presenceIds = [], statusIds = [], bioIds = [], avatarIds = [];
        if (query.Keys is { } keys)
        {
            var parsed = keys.Select(ParseKey).OfType<(string Type, long RowId)>().ToList();
            wanted = parsed.Select(k => $"{k.Type}:{k.RowId}").ToHashSet(StringComparer.Ordinal);
            types = types.Where(t => parsed.Any(k => k.Type == t)).ToArray();
            if (types.Length == 0) return [];
            long[] IdsOf(params string[] of) => parsed.Where(k => of.Contains(k.Type)).Select(k => k.RowId).Distinct().ToArray();
            (presenceIds, statusIds, bioIds, avatarIds) = (IdsOf("GPS", "Online", "Offline"), IdsOf("Status"), IdsOf("Bio"), IdsOf("Avatar"));
            limit = 100_000;
        }
        var search = query.Search.Trim();
        var like = LikePattern.Containing(search);
        var locationSearch = search.StartsWith("wrld_", StringComparison.Ordinal) || search.StartsWith("grp_", StringComparison.Ordinal);

        // Read once: the vip filter and each row's favorite flag both need it.
        var groups = await FavoriteFriends.GroupsAsync(db, accountId, ct);
        var friendIds = db.Friendships.Where(f => f.OwnerUserId == accountId).Select(f => f.FriendUserId);
        if (query.Vip)
        {
            friendIds = friendIds.Intersect(FavoriteFriends.Ids(db, accountId, groups));
        }
        // Every source reads its rows through friendIds, so one filter here leaves the excluded users out of all of them.
        if (query.ExcludeUserIds.Count > 0)
        {
            var excluded = query.ExcludeUserIds.Take(MaxExcludedUsers).ToArray();
            friendIds = friendIds.Where(id => !excluded.Contains(id));
        }

        var rows = new List<FeedEntry>();

        var wantsGps = types.Contains("GPS");
        var wantsOnline = types.Contains("Online");
        var wantsOffline = types.Contains("Offline");
        if (wantsGps || wantsOnline || wantsOffline)
        {
            string[] nonPlaces = ["", "offline", "offline:offline", "traveling", "traveling:traveling"];
            var q = db.PresenceEvents.AsNoTracking()
                .Where(e => friendIds.Contains(e.UserId) && e.PreviousState != null)
                // Older pipeline events could leave doubled tags on either side of a move.
                .Where(e => e.Kind != PresenceKind.Location || (e.PreviousState == UserState.Online
                    && e.PreviousLocation != null && e.Location != null && e.PreviousLocation != e.Location
                    && !nonPlaces.Contains(e.PreviousLocation) && !nonPlaces.Contains(e.Location)));
            // Kind -> feed type: a move is GPS; leaving the game is Offline; entering it is Online.
            if (!wantsGps) q = q.Where(e => e.Kind != PresenceKind.Location);
            if (!wantsOffline) q = q.Where(e => !((e.Kind == PresenceKind.Offline || e.Kind == PresenceKind.Active) && e.PreviousState == UserState.Online));
            if (!wantsOnline) q = q.Where(e => !(e.Kind == PresenceKind.Online && e.PreviousState != UserState.Online));
            q = q.Where(e => e.Kind == PresenceKind.Location
                             || ((e.Kind == PresenceKind.Offline || e.Kind == PresenceKind.Active) && e.PreviousState == UserState.Online)
                             || (e.Kind == PresenceKind.Online && e.PreviousState != UserState.Online));
            q = ApplyDates(q, e => e.At, query);
            if (wanted is not null) q = q.Where(e => presenceIds.Contains(e.Id));
            if (query.UserId is { } presenceOf) q = q.Where(e => e.UserId == presenceOf);
            if (query.After is { } afterPresence)
            {
                var (at, below) = (afterPresence.At, afterPresence.IdBelow(PresenceSource));
                q = q.Where(e => e.At < at || (e.At == at && e.Id < below));
            }
            if (search.Length > 0)
            {
                q = locationSearch
                    ? q.Where(e => (e.Location != null && EF.Functions.ILike(e.Location, like, LikePattern.Escape)) || (e.PreviousLocation != null && EF.Functions.ILike(e.PreviousLocation, like, LikePattern.Escape)))
                    : q.Where(e => EF.Functions.ILike(e.User.DisplayName, like, LikePattern.Escape)
                                   || (e.Instance != null && EF.Functions.ILike(e.Instance.World.Name, like, LikePattern.Escape))
                                   || (e.Instance != null && e.Instance.Group != null && EF.Functions.ILike(e.Instance.Group.Name, like, LikePattern.Escape)));
            }
            var presence = await q.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(limit)
                .Select(e => new
                {
                    e.Id, e.At, e.UserId, e.User.DisplayName, e.Kind, e.PreviousState, e.Location, e.PreviousLocation, e.DurationAtPrevious,
                    WorldName = e.Instance != null ? e.Instance.World.Name : null,
                    GroupName = e.Instance != null && e.Instance.Group != null ? e.Instance.Group.Name : null,
                })
                .ToListAsync(ct);

            // Offline rows show where they were; GPS rows show both sides. Name the previous worlds in one go.
            var previousNames = await LocationQueries.NamesAsync(db, presence.Select(p => p.PreviousLocation), ct);

            foreach (var p in presence)
            {
                var previous = VrchatLocation.Parse(p.PreviousLocation);
                var previousWorld = previous.WorldId.Length > 0 ? previousNames.Worlds.GetValueOrDefault(previous.WorldId) : null;
                var previousGroup = previous.GroupId is not null ? previousNames.Groups.GetValueOrDefault(previous.GroupId) : null;
                if (p.Kind == PresenceKind.Location)
                {
                    rows.Add(new FeedEntry
                    {
                        Type = "GPS", RowId = p.Id, CreatedAt = p.At, UserId = p.UserId, DisplayName = p.DisplayName,
                        Location = p.Location, WorldName = p.WorldName, GroupName = p.GroupName,
                        PreviousLocation = p.PreviousLocation, PreviousWorldName = previousWorld,
                        Time = (long?)p.DurationAtPrevious?.TotalMilliseconds,
                    });
                }
                else if (p.Kind == PresenceKind.Online)
                {
                    rows.Add(new FeedEntry
                    {
                        Type = "Online", RowId = p.Id, CreatedAt = p.At, UserId = p.UserId, DisplayName = p.DisplayName,
                        Location = p.Location, WorldName = p.WorldName, GroupName = p.GroupName,
                    });
                }
                else
                {
                    rows.Add(new FeedEntry
                    {
                        Type = "Offline", RowId = p.Id, CreatedAt = p.At, UserId = p.UserId, DisplayName = p.DisplayName,
                        Location = p.PreviousLocation, WorldName = previousWorld, GroupName = previousGroup,
                        Time = (long?)p.DurationAtPrevious?.TotalMilliseconds,
                    });
                }
            }
        }

        if (types.Contains("Status") && !locationSearch)
        {
            var q = db.UserStatusChanges.AsNoTracking().Where(c => friendIds.Contains(c.UserId));
            q = ApplyDates(q, c => c.ChangedAt, query);
            if (wanted is not null) q = q.Where(c => statusIds.Contains(c.Id));
            if (query.UserId is { } statusOf) q = q.Where(c => c.UserId == statusOf);
            if (query.After is { } afterStatus)
            {
                var (at, below) = (afterStatus.At, afterStatus.IdBelow(StatusSource));
                q = q.Where(c => c.ChangedAt < at || (c.ChangedAt == at && c.Id < below));
            }
            if (search.Length > 0)
                q = q.Where(c => EF.Functions.ILike(c.User.DisplayName, like, LikePattern.Escape) || EF.Functions.ILike(c.Status, like, LikePattern.Escape) || (c.StatusDescription != null && EF.Functions.ILike(c.StatusDescription, like, LikePattern.Escape)));
            rows.AddRange(await q.OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id).Take(limit)
                .Select(c => new FeedEntry
                {
                    Type = "Status", RowId = c.Id, CreatedAt = c.ChangedAt, UserId = c.UserId, DisplayName = c.User.DisplayName,
                    Status = c.Status, StatusDescription = c.StatusDescription, PreviousStatus = c.PreviousStatus, PreviousStatusDescription = c.PreviousStatusDescription,
                }).ToListAsync(ct));
        }

        if (types.Contains("Bio") && !locationSearch)
        {
            var q = db.UserBioChanges.AsNoTracking().Where(c => friendIds.Contains(c.UserId));
            q = ApplyDates(q, c => c.ChangedAt, query);
            if (wanted is not null) q = q.Where(c => bioIds.Contains(c.Id));
            if (query.UserId is { } bioOf) q = q.Where(c => c.UserId == bioOf);
            if (query.After is { } afterBio)
            {
                var (at, below) = (afterBio.At, afterBio.IdBelow(BioSource));
                q = q.Where(c => c.ChangedAt < at || (c.ChangedAt == at && c.Id < below));
            }
            // As the original's searchFeedDatabase: the name, the new bio and the links, not the
            // previous bio. The original matches the links' JSON text; Npgsql cannot translate an
            // ILike inside BioLinks.Any, so the links are joined into one string (array_to_string,
            // and LocalFunctions.Join on SQLite).
            if (search.Length > 0)
                q = q.Where(c => EF.Functions.ILike(c.User.DisplayName, like, LikePattern.Escape) || (c.Bio != null && EF.Functions.ILike(c.Bio, like, LikePattern.Escape)) || EF.Functions.ILike(string.Join("\n", c.BioLinks), like, LikePattern.Escape));
            rows.AddRange(await q.OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id).Take(limit)
                .Select(c => new FeedEntry
                {
                    Type = "Bio", RowId = c.Id, CreatedAt = c.ChangedAt, UserId = c.UserId, DisplayName = c.User.DisplayName,
                    Bio = c.Bio, PreviousBio = c.PreviousBio, BioLinks = c.BioLinks, PreviousBioLinks = c.PreviousBioLinks,
                }).ToListAsync(ct));
        }

        if (types.Contains("Avatar") && !locationSearch)
        {
            var q = db.UserAvatarChanges.AsNoTracking().Where(c => friendIds.Contains(c.UserId));
            q = ApplyDates(q, c => c.ChangedAt, query);
            if (wanted is not null) q = q.Where(c => avatarIds.Contains(c.Id));
            if (query.UserId is { } avatarOf) q = q.Where(c => c.UserId == avatarOf);
            if (query.After is { } afterAvatar)
            {
                var (at, below) = (afterAvatar.At, afterAvatar.IdBelow(AvatarSource));
                q = q.Where(c => c.ChangedAt < at || (c.ChangedAt == at && c.Id < below));
            }
            if (search.Length > 0)
            {
                q = SearchAvatars(db, q, search, like);
            }
            rows.AddRange(await q.OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id).Take(limit)
                .Select(c => new FeedEntry
                {
                    Type = "Avatar", RowId = c.Id, CreatedAt = c.ChangedAt, UserId = c.UserId, DisplayName = c.User.DisplayName,
                    OwnerId = c.AvatarOwnerId, PreviousOwnerId = c.PreviousAvatarOwnerId, AvatarName = c.AvatarName, PreviousAvatarName = c.PreviousAvatarName,
                    CurrentAvatarImageUrl = c.ImageUrl, CurrentAvatarThumbnailImageUrl = c.ThumbnailImageUrl,
                    PreviousCurrentAvatarImageUrl = c.PreviousImageUrl, PreviousCurrentAvatarThumbnailImageUrl = c.PreviousThumbnailImageUrl,
                }).ToListAsync(ct));
        }

        // The table breaks a tie of time and id, so the order is total and a cursor names one place in it.
        var page = rows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.RowId).ThenByDescending(r => SourceOf(r.Type))
            .Where(r => wanted is null || wanted.Contains(r.Key)).Take(limit).ToList();

        // One query for all the rows: which of their users are favorites.
        if (page.Count > 0)
        {
            var userIds = page.Select(r => r.UserId).Distinct().ToArray();
            var favorites = (await FavoriteFriends.Ids(db, accountId, groups).Where(id => userIds.Contains(id)).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            foreach (var row in page) row.IsFavorite = favorites.Contains(row.UserId);
        }
        await FillAvatarHintsAsync(db, page, ct);
        return page;
    }

    private static IQueryable<UserAvatarChange> SearchAvatars(VrcxContext db, IQueryable<UserAvatarChange> changes, string search, string like)
    {
        // Resolve missing hints before filtering and paging. Join the URL sets in bulk
        // rather than scanning the avatar catalogue once per imported change.
        var missing = changes.Where(c => string.IsNullOrEmpty(c.AvatarOwnerId) || string.IsNullOrEmpty(c.AvatarName));
        var pictures = missing.Select(c => new { c.Id, c.AvatarOwnerId, Url = c.ImageUrl, Full = true })
            .Concat(missing.Select(c => new { c.Id, c.AvatarOwnerId, Url = c.ThumbnailImageUrl, Full = false }));
        var known = db.Avatars.Select(a => new { a.Id, a.AuthorId, Url = a.ImageUrl })
            .Concat(db.Avatars.Select(a => new { a.Id, a.AuthorId, Url = a.ThumbnailImageUrl }));
        // As in FillAvatarHintsAsync, prefer the full picture and break ties by avatar ID.
        var hints = from p in pictures
                    join a in known on p.Url equals a.Url
                    where !string.IsNullOrEmpty(p.Url) && (string.IsNullOrEmpty(p.AvatarOwnerId) || p.AvatarOwnerId == a.AuthorId)
                    group new { p.Full, a.Id } by p.Id into g
                    select new { Id = g.Key, AvatarId = g.Min(x => x.Full ? x.Id : null) ?? g.Min(x => x.Id) };

        var own = search.Contains("private", StringComparison.OrdinalIgnoreCase);
        var other = !own && search.Contains("public", StringComparison.OrdinalIgnoreCase);
        return from c in changes
               join h in hints on c.Id equals h.Id into matches
               from h in matches.DefaultIfEmpty()
               join a in db.Avatars on h.AvatarId equals a.Id into avatars
               from a in avatars.DefaultIfEmpty()
               let owner = string.IsNullOrEmpty(c.AvatarOwnerId) ? a.AuthorId : c.AvatarOwnerId
               let name = string.IsNullOrEmpty(c.AvatarName) ? a.Name : c.AvatarName
               where (own && owner == c.UserId) || (other && owner != c.UserId) ||
                   EF.Functions.ILike(c.User.DisplayName, like, LikePattern.Escape) ||
                   (name != null && EF.Functions.ILike(name, like, LikePattern.Escape))
               select c;
    }

    // Original feed rows often have only the previous picture. Recover missing hints
    // from known images in one read, without asking VRChat or rewriting historical names.
    private static async Task FillAvatarHintsAsync(VrcxContext db, List<FeedEntry> page, CancellationToken ct)
    {
        var rows = page.Where(r => r.Type == "Avatar").ToArray();
        var urls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.AvatarName) || string.IsNullOrEmpty(row.OwnerId))
                Add(row.CurrentAvatarImageUrl, row.CurrentAvatarThumbnailImageUrl);
            if (string.IsNullOrEmpty(row.PreviousAvatarName) || string.IsNullOrEmpty(row.PreviousOwnerId))
                Add(row.PreviousCurrentAvatarImageUrl, row.PreviousCurrentAvatarThumbnailImageUrl);
        }
        if (urls.Count == 0) return;

        var known = await db.Avatars.AsNoTracking()
            .Where(a => urls.Contains(a.ImageUrl!) || urls.Contains(a.ThumbnailImageUrl!))
            .OrderBy(a => a.Id).Select(a => new { a.ImageUrl, a.ThumbnailImageUrl, a.Name, a.AuthorId }).ToListAsync(ct);
        var byUrl = known.SelectMany(a => new[] { a.ImageUrl, a.ThumbnailImageUrl }.Select(url => (url, a)))
            .Where(x => !string.IsNullOrEmpty(x.url)).ToLookup(x => x.url!, x => x.a);
        foreach (var row in rows)
        {
            (row.OwnerId, row.AvatarName) = Fill(row.OwnerId, row.AvatarName, row.CurrentAvatarImageUrl, row.CurrentAvatarThumbnailImageUrl);
            (row.PreviousOwnerId, row.PreviousAvatarName) = Fill(row.PreviousOwnerId, row.PreviousAvatarName, row.PreviousCurrentAvatarImageUrl, row.PreviousCurrentAvatarThumbnailImageUrl);
        }

        void Add(string? full, string? thumb)
        {
            if (!string.IsNullOrEmpty(full)) urls.Add(full);
            if (!string.IsNullOrEmpty(thumb)) urls.Add(thumb);
        }

        (string?, string?) Fill(string? owner, string? name, string? full, string? thumb)
        {
            var match = byUrl[full ?? ""].Concat(byUrl[thumb ?? ""]).FirstOrDefault(a => string.IsNullOrEmpty(owner) || owner == a.AuthorId);
            if (match is null) return (owner, name);
            return (string.IsNullOrEmpty(owner) ? match.AuthorId : owner, string.IsNullOrEmpty(name) ? match.Name : name);
        }
    }

    private static IQueryable<T> ApplyDates<T>(IQueryable<T> q, System.Linq.Expressions.Expression<Func<T, DateTimeOffset>> at, FeedQuery query)
    {
        if (query.From is { } from) q = q.Where(Lambda(at, x => x >= from));
        if (query.To is { } to) q = q.Where(Lambda(at, x => x <= to));
        return q;
    }

    private static System.Linq.Expressions.Expression<Func<T, bool>> Lambda<T>(
        System.Linq.Expressions.Expression<Func<T, DateTimeOffset>> selector,
        System.Linq.Expressions.Expression<Func<DateTimeOffset, bool>> predicate)
    {
        var parameter = selector.Parameters[0];
        var body = new Replace(predicate.Parameters[0], selector.Body).Visit(predicate.Body)!;
        return System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    private sealed class Replace(System.Linq.Expressions.Expression from, System.Linq.Expressions.Expression to) : System.Linq.Expressions.ExpressionVisitor
    {
        public override System.Linq.Expressions.Expression? Visit(System.Linq.Expressions.Expression? node) => node == from ? to : base.Visit(node);
    }
}
