using Google.Protobuf.Collections;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Live.Photon;

namespace VRCX.Common.Features.Desktop;

// PhotonService owns the in-memory lobby. Its coalesced change notification also
// covers metadata filled in after a join and a reset into a different instance.
public sealed class PhotonTopic : ILiveTopic
{
    public string Name => "photon";
    public bool AccountScoped => true;

    private readonly PhotonService _service;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Subscription>> _accounts = [];

    public PhotonTopic(PhotonService service)
    {
        _service = service;
        service.Changed += Publish;
    }

    private sealed class Subscription(PhotonTopic topic, string account, ITopicSink sink, PhotonLobbySnapshot sent) : IDisposable
    {
        public ITopicSink Sink { get; } = sink;
        public PhotonLobbySnapshot Sent { get; set; } = sent;

        public void Dispose()
        {
            lock (topic._gate)
            {
                if (!topic._accounts.TryGetValue(account, out var listeners)) return;
                listeners.Remove(this);
                if (listeners.Count == 0) topic._accounts.Remove(account);
            }
        }
    }

    public Task<IDisposable> SubscribeAsync(string accountId, ITopicSink sink, CancellationToken ct)
    {
        lock (_gate)
        {
            var snapshot = Message(_service.Snapshot(accountId));
            sink.Snapshot(new TopicSnapshot { Photon = snapshot });
            var subscription = new Subscription(this, accountId, sink, snapshot);
            if (!_accounts.TryGetValue(accountId, out var listeners)) _accounts[accountId] = listeners = [];
            listeners.Add(subscription);
            return Task.FromResult<IDisposable>(subscription);
        }
    }

    private void Publish(string account)
    {
        lock (_gate)
        {
            if (!_accounts.TryGetValue(account, out var listeners)) return;
            var next = Message(_service.Snapshot(account));
            foreach (var listener in listeners.ToArray())
            {
                if (!listener.Sink.IsOpen) continue;
                var old = listener.Sent;
                var delta = new PhotonLobbyDelta();
                if (!next.State.Equals(old.State)) delta.State = next.State;
                delta.Events = Patch(old.Events, next.Events);
                delta.PreviousEvents = Patch(old.PreviousEvents, next.PreviousEvents);
                if (delta.State is null && delta.Events is null && delta.PreviousEvents is null) continue;
                listener.Sent = next;
                listener.Sink.Delta(new TopicDelta { Photon = delta });
            }
        }
    }

    private static LobbyPatch? Patch(RepeatedField<LobbyEvent> before, RepeatedField<LobbyEvent> after)
    {
        if (before.Equals(after)) return null;
        var start = before.Count == 0 ? -1 : after.IndexOf(before[0]);
        // A late name correction or a room change may invalidate the entire overlap.
        if (start < 0 || !after.Skip(start).SequenceEqual(before.Take(after.Count - start))) start = after.Count;
        var patch = new LobbyPatch { Keep = after.Count - start };
        patch.Prepend.AddRange(after.Take(start));
        return patch;
    }

    private static PhotonLobbySnapshot Message(PhotonSnapshot lobby)
    {
        var state = new LobbyState { Enabled = lobby.Enabled, Master = lobby.Master, CurrentUser = lobby.CurrentUser };
        if (lobby.Location is { } location) state.Location = location;
        state.Players.AddRange(lobby.Players.Select(Map));
        state.Timeouts.AddRange(lobby.Timeouts.Select(Map));
        var result = new PhotonLobbySnapshot { State = state };
        result.Events.AddRange(lobby.Events.Select(Map));
        result.PreviousEvents.AddRange(lobby.PreviousEvents.Select(Map));
        return result;
    }

    private static LobbyJoin Map(PhotonJoin row)
    {
        var result = new LobbyJoin();
        if (row.JoinTime is { } joinTime) result.JoinTime = joinTime.ToString("O");
        result.HasInstantiated = row.HasInstantiated;
        if (row.InVrMode is { } inVrMode) result.InVrMode = inVrMode;
        if (row.AvatarEyeHeight is { } avatarEyeHeight) result.AvatarEyeHeight = avatarEyeHeight;
        if (row.CanModerateInstance is { } canModerateInstance) result.CanModerateInstance = canModerateInstance;
        if (row.GroupOnNameplate is { } groupOnNameplate) result.GroupOnNameplate = groupOnNameplate;
        if (row.ShowGroupBadgeToOthers is { } showGroupBadgeToOthers) result.ShowGroupBadgeToOthers = showGroupBadgeToOthers;
        if (row.ShowSocialRank is { } showSocialRank) result.ShowSocialRank = showSocialRank;
        if (row.UseImpostorAsFallback is { } useImpostorAsFallback) result.UseImpostorAsFallback = useImpostorAsFallback;
        if (row.Platform is { } platform) result.Platform = platform;
        return result;
    }

    private static LobbyAvatar Map(PhotonAvatar row)
    {
        var result = new LobbyAvatar();
        if (row.Id is { } id) result.Id = id;
        if (row.Name is { } name) result.Name = name;
        if (row.Description is { } description) result.Description = description;
        if (row.AuthorId is { } authorId) result.AuthorId = authorId;
        if (row.AuthorName is { } authorName) result.AuthorName = authorName;
        if (row.ReleaseStatus is { } releaseStatus) result.ReleaseStatus = releaseStatus;
        if (row.ImageUrl is { } imageUrl) result.ImageUrl = imageUrl;
        if (row.ThumbnailImageUrl is { } thumbnailImageUrl) result.ThumbnailImageUrl = thumbnailImageUrl;
        return result;
    }

    private static LobbyEvent Map(PhotonFeedEntry row)
    {
        var result = new LobbyEvent();
        result.CreatedAt = row.CreatedAt.ToString("O");
        result.Type = row.Type;
        if (row.Text is { } text) result.Text = text;
        if (row.Color is { } color) result.Color = color;
        if (row.PhotonId is { } photonId) result.PhotonId = photonId;
        result.DisplayName = row.DisplayName;
        result.UserId = row.UserId;
        result.IsMaster = row.IsMaster;
        if (row.IsModerator is { } isModerator) result.IsModerator = isModerator;
        if (row.Avatar is { } avatar) result.Avatar = Map(avatar);
        if (row.Platform is { } platform) result.Platform = platform;
        if (row.Status is { } status) result.Status = status;
        if (row.PreviousStatus is { } previousStatus) result.PreviousStatus = previousStatus;
        if (row.StatusDescription is { } statusDescription) result.StatusDescription = statusDescription;
        if (row.PreviousStatusDescription is { } previousStatusDescription) result.PreviousStatusDescription = previousStatusDescription;
        if (row.GroupId is { } groupId) result.GroupId = groupId;
        if (row.GroupName is { } groupName) result.GroupName = groupName;
        if (row.PreviousGroupId is { } previousGroupId) result.PreviousGroupId = previousGroupId;
        if (row.PreviousGroupName is { } previousGroupName) result.PreviousGroupName = previousGroupName;
        if (row.ShortName is { } shortName) result.ShortName = shortName;
        if (row.Location is { } location) result.Location = location;
        if (row.WorldName is { } worldName) result.WorldName = worldName;
        if (row.ImageUrl is { } imageUrl) result.ImageUrl = imageUrl;
        if (row.FileId is { } fileId) result.FileId = fileId;
        return result;
    }

    private static LobbyPlayer Map(PhotonPlayer row)
    {
        var result = new LobbyPlayer();
        result.PhotonId = row.PhotonId;
        if (row.UserId is { } userId) result.UserId = userId;
        if (row.DisplayName is { } displayName) result.DisplayName = displayName;
        result.IsMaster = row.IsMaster;
        if (row.Join is { } join) result.Join = Map(join);
        return result;
    }

    private static LobbyTimeout Map(PhotonTimeout row)
    {
        var result = new LobbyTimeout();
        result.UserId = row.UserId;
        result.DisplayName = row.DisplayName;
        result.Time = row.Time;
        result.RawTime = row.RawTime;
        return result;
    }
}
