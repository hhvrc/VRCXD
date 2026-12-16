using Google.Protobuf.WellKnownTypes;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Feed;

/// <summary>
/// The "feed" topic: an account's feed as GET feed lists it with every type and no filter (the rows
/// come from the same <see cref="FeedService"/>), streamed as whole-row upserts and removals.
/// <see cref="FeedWriter"/> says which rows changed.
/// <para>
/// The state is the newest <see cref="Cap"/> rows: the Feed page reads older rows, and the types,
/// search, date range and excluded users views, over REST, and lays these over them. Each row
/// carries what those filters look at (the user, the names, the texts, the favorite flag), so a
/// page can apply them to what it holds and keep them live. A row pushed past the cap by newer
/// ones is forgotten here and stays in the client's copy until it subscribes again.
/// </para>
/// <para>
/// A new row is not known to be an account's until it is read through that account's friends, so
/// the rows the ingest adds are read by every subscribed account, and each keeps its own. A row
/// shows the user's current name, its places' names and whether the user is a favorite, so those
/// changing send the rows that show them again.
/// </para>
/// </summary>
public sealed class FeedTopic(FeedService feed, ILogger<FeedTopic> logger) : AccountRowsTopic<FeedRow>(logger)
{
    public const string TopicName = "feed";

    /// <summary>How many of the newest rows the topic carries: the Feed table's default size.</summary>
    public const int Cap = 500;

    public override string Name => TopicName;

    protected override string KeyOf(FeedRow row) => row.Key;

    /// <summary>Rows with these keys were added or changed, in whichever accounts' feeds they are.</summary>
    public void RowsChanged(IReadOnlyCollection<string> keys) => ChangedEverywhere(keys);

    /// <summary>These users' names changed: the rows showing them are sent again.</summary>
    public void UsersChanged(IReadOnlyCollection<string> userIds)
    {
        if (userIds.Count == 0) return;
        var users = userIds.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => users.Contains(row.UserId));
    }

    /// <summary>These worlds' names changed: the rows whose location or previous location is in one are sent again.</summary>
    public void WorldsChanged(IReadOnlyCollection<string> worldIds)
    {
        if (worldIds.Count == 0) return;
        var worlds = worldIds.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => Places(row).Any(p => worlds.Contains(p.WorldId)));
    }

    /// <summary>These groups' names changed: the rows whose location or previous location is of one are sent again.</summary>
    public void GroupsChanged(IReadOnlyCollection<string> groupIds)
    {
        if (groupIds.Count == 0) return;
        var groups = groupIds.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => Places(row).Any(p => p.GroupId is not null && groups.Contains(p.GroupId)));
    }

    /// <summary>These instances got their group, which names the rows at them: the rows with one of these locations are sent again.</summary>
    public void LocationsChanged(IReadOnlyCollection<string> instanceLocations)
    {
        if (instanceLocations.Count == 0) return;
        var locations = instanceLocations.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => Places(row).Any(p => locations.Contains(p.InstanceLocation)));
    }

    private static IEnumerable<VrchatLocation> Places(FeedRow row)
    {
        if (row.Location.Length > 0) yield return VrchatLocation.Parse(row.Location);
        if (row.PreviousLocation.Length > 0) yield return VrchatLocation.Parse(row.PreviousLocation);
    }

    protected override async Task<List<FeedRow>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct)
    {
        var rows = await feed.QueryAsync(accountId, keys is null ? new FeedQuery { Limit = Cap } : new FeedQuery { Keys = keys }, ct);
        return rows.Select(Row).ToList();
    }

    protected override IEnumerable<string> Forget(IReadOnlyDictionary<string, FeedRow> rows) =>
        rows.Count <= Cap ? [] : Ordered(rows.Values).Skip(Cap).Select(r => r.Key);

    protected override TopicSnapshot ToSnapshot(IReadOnlyCollection<FeedRow> rows)
    {
        var snapshot = new FeedSnapshot();
        snapshot.Rows.AddRange(Ordered(rows));
        return new TopicSnapshot { Feed = snapshot };
    }

    protected override TopicDelta ToDelta(IReadOnlyCollection<FeedRow> upserts, IReadOnlyCollection<string> removedKeys)
    {
        var delta = new FeedDelta();
        delta.Upserts.AddRange(Ordered(upserts));
        delta.RemovedKeys.AddRange(removedKeys);
        return new TopicDelta { Feed = delta };
    }

    /// <summary>Newest first, ties by id and then source: the order GET feed lists them in.</summary>
    private static IEnumerable<FeedRow> Ordered(IEnumerable<FeedRow> rows) =>
        rows.OrderByDescending(r => r.CreatedAt.ToDateTimeOffset()).ThenByDescending(r => r.RowId).ThenByDescending(r => FeedService.SourceOf(r.Type));

    /// <summary>The wire shape of one GET feed row.</summary>
    public static FeedRow Row(FeedEntry e)
    {
        var row = new FeedRow
        {
            Key = e.Key,
            Type = e.Type,
            RowId = e.RowId,
            CreatedAt = Timestamp.FromDateTimeOffset(e.CreatedAt),
            UserId = e.UserId,
            DisplayName = e.DisplayName,
            Location = e.Location ?? "",
            WorldName = e.WorldName ?? "",
            GroupName = e.GroupName ?? "",
            PreviousLocation = e.PreviousLocation ?? "",
            PreviousWorldName = e.PreviousWorldName ?? "",
            Status = e.Status ?? "",
            StatusDescription = e.StatusDescription ?? "",
            PreviousStatus = e.PreviousStatus ?? "",
            PreviousStatusDescription = e.PreviousStatusDescription ?? "",
            Bio = e.Bio ?? "",
            PreviousBio = e.PreviousBio ?? "",
            OwnerId = e.OwnerId ?? "",
            PreviousOwnerId = e.PreviousOwnerId ?? "",
            AvatarName = e.AvatarName ?? "",
            PreviousAvatarName = e.PreviousAvatarName ?? "",
            CurrentAvatarImageUrl = e.CurrentAvatarImageUrl ?? "",
            CurrentAvatarThumbnailImageUrl = e.CurrentAvatarThumbnailImageUrl ?? "",
            PreviousCurrentAvatarImageUrl = e.PreviousCurrentAvatarImageUrl ?? "",
            PreviousCurrentAvatarThumbnailImageUrl = e.PreviousCurrentAvatarThumbnailImageUrl ?? "",
            IsFavorite = e.IsFavorite,
        };
        if (e.Time is { } time) row.TimeMs = time;
        if (e.BioLinks is { } links) row.BioLinks.AddRange(links);
        if (e.PreviousBioLinks is { } previous) row.PreviousBioLinks.AddRange(previous);
        return row;
    }
}
