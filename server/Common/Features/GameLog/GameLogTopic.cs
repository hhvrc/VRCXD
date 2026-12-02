using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.GameLog;

/// <summary>
/// The "game_log" topic: an account's game log as GET game-log lists it with every type and no
/// filter (the rows come from the same <see cref="GameLogQueries"/>), streamed as whole-row upserts
/// and removals. <see cref="GameLogWriter"/> says which rows changed.
/// <para>
/// The state is the newest <see cref="Cap"/> rows: the Game Log page reads older rows, and the
/// filtered and searched views, over REST, and lays these over them. A row pushed past the cap by
/// newer ones is forgotten here and stays in the client's copy until it subscribes again.
/// </para>
/// <para>
/// A new row is not known to be an account's until it is read through that account's scope (an
/// instance it was in), so the rows the agent's batches add are read by every subscribed account,
/// and each keeps its own. A row shows the user's current name, whether they are a friend or a
/// favorite, and its world's name, so those changing send the rows that show them again.
/// </para>
/// </summary>
public sealed class GameLogTopic(IDbContextFactory<VrcxContext> dbFactory, IPresenceCache presence, DesktopClients desktops, ILogger<GameLogTopic> logger)
    : AccountRowsTopic<GameLogRow>(logger)
{
    public const string TopicName = "game_log";

    /// <summary>How many of the newest rows the topic carries: the Game Log table's default size.</summary>
    public const int Cap = 500;

    public override string Name => TopicName;

    protected override string KeyOf(GameLogRow row) => row.Key;

    /// <summary>Rows with these keys were added or changed, in whichever accounts' game logs they are.</summary>
    public void RowsChanged(IReadOnlyCollection<string> keys) => ChangedEverywhere(keys);

    /// <summary>These users' names, or whether they are a friend or favorite of an account, changed: the rows showing them are sent again.</summary>
    public void UsersChanged(IReadOnlyCollection<string> userIds)
    {
        if (userIds.Count == 0) return;
        var users = userIds.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => users.Contains(row.UserId));
    }

    /// <summary>These worlds' names changed: the rows naming them are sent again.</summary>
    public void WorldsChanged(IReadOnlyCollection<string> worldIds)
    {
        if (worldIds.Count == 0) return;
        var worlds = worldIds.ToHashSet(StringComparer.Ordinal);
        ChangedWhere(row => worlds.Contains(row.WorldId));
    }

    protected override async Task<List<GameLogRow>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var queries = new GameLogQueries(db, presence, desktops);
        var rows = keys is null
            ? await queries.ListAsync(accountId, null, null, vip: false, Cap, ct)
            : await queries.RowsAsync(accountId, keys, ct);
        return rows.Select(Row).ToList();
    }

    protected override IEnumerable<string> Forget(IReadOnlyDictionary<string, GameLogRow> rows) =>
        rows.Count <= Cap ? [] : Ordered(rows.Values).Skip(Cap).Select(r => r.Key);

    protected override TopicSnapshot ToSnapshot(IReadOnlyCollection<GameLogRow> rows)
    {
        var snapshot = new GameLogSnapshot();
        snapshot.Rows.AddRange(Ordered(rows));
        return new TopicSnapshot { GameLog = snapshot };
    }

    protected override TopicDelta ToDelta(IReadOnlyCollection<GameLogRow> upserts, IReadOnlyCollection<string> removedKeys)
    {
        var delta = new GameLogDelta();
        delta.Upserts.AddRange(Ordered(upserts));
        delta.RemovedKeys.AddRange(removedKeys);
        return new TopicDelta { GameLog = delta };
    }

    /// <summary>Newest first, then by key: the order GET game-log lists them in.</summary>
    private static IEnumerable<GameLogRow> Ordered(IEnumerable<GameLogRow> rows) =>
        rows.OrderByDescending(r => r.CreatedAt.ToDateTimeOffset()).ThenBy(r => r.Key, StringComparer.Ordinal);

    /// <summary>The wire shape of one GET game-log row.</summary>
    public static GameLogRow Row(GameLogRowResponse r)
    {
        var row = new GameLogRow
        {
            Key = r.Key,
            Id = r.Id,
            Type = r.Type,
            CreatedAt = Timestamp.FromDateTimeOffset(r.CreatedAt),
            Location = r.Location ?? "",
            WorldId = r.WorldId ?? "",
            WorldName = r.WorldName ?? "",
            GroupName = r.GroupName ?? "",
            UserId = r.UserId ?? "",
            DisplayName = r.DisplayName ?? "",
            VideoUrl = r.VideoUrl ?? "",
            VideoName = r.VideoName ?? "",
            VideoId = r.VideoId ?? "",
            ResourceUrl = r.ResourceUrl ?? "",
            Data = r.Data ?? "",
            Message = r.Message ?? "",
            InstanceId = r.InstanceId ?? "",
            IsFriend = r.IsFriend,
            IsFavorite = r.IsFavorite,
        };
        if (r.TimeMs is { } time) row.TimeMs = time;
        if (r.VideoPos is { } pos) row.VideoPos = pos;
        if (r.VideoLength is { } length) row.VideoLength = length;
        return row;
    }
}
