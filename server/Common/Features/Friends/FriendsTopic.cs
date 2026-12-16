using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Friends;

/// <summary>
/// The "friends" topic: an account's friend list as GET friends returns it (the rows come from the
/// same <see cref="FriendQueries.ListFriendsAsync"/>), streamed as whole-row upserts and removals.
/// <para>
/// <see cref="FriendWriter"/> says which users or friendships changed; the account's feed
/// (<see cref="AccountRowsTopic{TRow}"/>) reads just those rows again and sends what differs from
/// what it sent before. So a burst for one friend is one delta, and a change nobody can see (a
/// refetch with the same values) is none. The original VRCX's friend store applies each pipeline
/// event to its friend refs; here the server does that once and every client gets the result.
/// </para>
/// </summary>
public sealed class FriendsTopic(IDbContextFactory<VrcxContext> dbFactory, IPresenceCache presence, IPendingPresenceQueue pending, ILogger<FriendsTopic> logger)
    : AccountRowsTopic<FriendEntry>(logger)
{
    public const string TopicName = "friends";

    public override string Name => TopicName;

    protected override string KeyOf(FriendEntry row) => row.UserId;

    /// <summary>
    /// Users whose profile, presence, pending offline or memo changed (committed): every account
    /// that has them as a friend sends their row again if it differs.
    /// </summary>
    internal void UsersChanged(IReadOnlyCollection<string> userIds) => ChangedAnywhere(userIds);

    /// <summary>The account's friendship with these users opened or ended (committed).</summary>
    internal void FriendshipsChanged(string accountId, IReadOnlyCollection<string> userIds) => Changed(accountId, userIds);

    protected override async Task<List<FriendEntry>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await new FriendQueries(db, presence, pending).ListFriendsAsync(accountId, ct, keys);
        return rows.Select(Entry).ToList();
    }

    protected override TopicSnapshot ToSnapshot(IReadOnlyCollection<FriendEntry> rows)
    {
        var snapshot = new FriendsSnapshot();
        snapshot.Friends.AddRange(rows.OrderBy(r => r.FriendNumber));
        return new TopicSnapshot { Friends = snapshot };
    }

    /// <summary>
    /// These friendships were found by the account's first friend sync (committed), before their
    /// <see cref="FriendshipsChanged"/>: the delta that sends them says so, as the friendship event's
    /// `initial` did.
    /// </summary>
    internal void FriendshipsFoundInitially(string accountId, IReadOnlyCollection<string> userIds) => Flag(accountId, userIds);

    protected override TopicDelta ToDelta(IReadOnlyCollection<FriendEntry> upserts, IReadOnlyCollection<string> removedKeys) =>
        ToDelta(upserts, removedKeys, new HashSet<string>(), null);

    protected override TopicDelta ToDelta(IReadOnlyCollection<FriendEntry> upserts, IReadOnlyCollection<string> removedKeys, IReadOnlySet<string> flagged, ExtraChange? extra)
    {
        var delta = new FriendsDelta();
        delta.Upserts.AddRange(upserts.OrderBy(r => r.FriendNumber));
        delta.RemovedUserIds.AddRange(removedKeys);
        delta.InitialUserIds.AddRange(flagged.Order(StringComparer.Ordinal));
        return new TopicDelta { Friends = delta };
    }

    /// <summary>The wire shape of one GET friends row.</summary>
    public static FriendEntry Entry(FriendResponse f)
    {
        var entry = new FriendEntry
        {
            UserId = f.UserId,
            FriendNumber = Unsigned.Of(f.FriendNumber),
            FriendsSince = Timestamp.FromDateTimeOffset(f.FriendsSince),
            DisplayName = f.DisplayName,
            TrustLevel = f.TrustLevel,
            State = VrcxEnums.Name(f.State),
            Status = f.Status,
            StatusDescription = f.StatusDescription ?? "",
            Location = f.Location ?? "",
            TravelingToLocation = f.TravelingToLocation ?? "",
            ThumbnailImageUrl = f.ThumbnailImageUrl ?? "",
            DeveloperType = f.DeveloperType,
            Platform = f.Platform ?? "",
            Nickname = f.Nickname ?? "",
            PendingOffline = f.PendingOffline,
            NameHue = Unsigned.Of(f.NameHue),
            IconFrame = f.IconFrame ?? "",
            ProfileEffect = f.ProfileEffect ?? "",
        };
        entry.Tags.AddRange(f.Tags);
        if (f.LocationSince is { } locationSince) entry.LocationSince = Timestamp.FromDateTimeOffset(locationSince);
        if (f.OnlineFor is { } onlineFor) entry.OnlineFor = Timestamp.FromDateTimeOffset(onlineFor);
        if (f.LastActivity is { } lastActivity) entry.LastActivity = Timestamp.FromDateTimeOffset(lastActivity);
        if (f.LastLogin is { } lastLogin) entry.LastLogin = Timestamp.FromDateTimeOffset(lastLogin);
        return entry;
    }
}
