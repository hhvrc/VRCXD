using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Friends;

/// <summary>
/// The original's Friend Log searches the entire history. Keep it together by user so a
/// change to their historical name replaces all affected entries in one delta.
/// </summary>
public sealed class FriendLogTopic(IDbContextFactory<VrcxContext> dbFactory, IPresenceCache presence, IPendingPresenceQueue pending, ILogger<FriendLogTopic> logger)
    : AccountRowsTopic<FriendLogHistory>(logger)
{
    public const string TopicName = "friend_log";
    public override string Name => TopicName;

    protected override string KeyOf(FriendLogHistory row) => row.UserId;

    // A baseline friend can acquire their first log entry through a name or trust change.
    internal void HistoryChanged(IReadOnlyCollection<string> users) => ChangedEverywhere(users);

    internal void Hidden(string account, HashSet<string> keys) =>
        ChangedWhere(history => history.Rows.Any(row => keys.Contains(row.Key)), account);

    protected override async Task<List<FriendLogHistory>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await new FriendQueries(db, presence, pending).FriendLogAsync(accountId, ct, onlyUserIds: keys);
        return rows.GroupBy(r => r.UserId).Select(group =>
        {
            var history = new FriendLogHistory { UserId = group.Key };
            history.Rows.AddRange(group.Select(Entry));
            return history;
        }).ToList();
    }

    private static FriendLogRow Entry(FriendLogEntryResponse row)
    {
        var entry = new FriendLogRow
        {
            Key = row.Key, Type = row.Type, CreatedAt = Timestamp.FromDateTimeOffset(row.CreatedAt), DisplayName = row.DisplayName,
        };
        if (row.PreviousDisplayName is { } previous) entry.PreviousDisplayName = previous;
        if (row.TrustLevel is { } trust) entry.TrustLevel = trust;
        if (row.PreviousTrustLevel is { } oldTrust) entry.PreviousTrustLevel = oldTrust;
        if (row.FriendNumber is { } number) entry.FriendNumber = number;
        return entry;
    }

    protected override TopicSnapshot ToSnapshot(IReadOnlyCollection<FriendLogHistory> rows)
    {
        var snapshot = new FriendLogSnapshot();
        snapshot.Histories.AddRange(rows);
        return new TopicSnapshot { FriendLog = snapshot };
    }

    protected override TopicDelta ToDelta(IReadOnlyCollection<FriendLogHistory> upserts, IReadOnlyCollection<string> removedKeys)
    {
        var delta = new FriendLogDelta();
        delta.Upserts.AddRange(upserts);
        delta.RemovedUserIds.AddRange(removedKeys);
        return new TopicDelta { FriendLog = delta };
    }
}
