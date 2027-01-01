using Microsoft.EntityFrameworkCore;
using VRCX.Common.Problems;
using VRCX.Common.Errors;
using VRCX.Common.Live;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Live.Photon;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Desktop;

/// <summary>A tag another program on the account's PC gave a user over the VRCX named pipe.</summary>
public sealed record CustomTagResponse(string UserId, string Tag, string? Colour);

public sealed class DesktopStatusResponse
{
    public required bool Connected { get; init; }
    public string? ClientId { get; init; }
    public string? ClientName { get; init; }
    public required bool GameRunning { get; init; }
    /// <summary>When VRChat started on the account's PC, while it runs.</summary>
    public DateTimeOffset? GameStartedAt { get; init; }
    /// <summary>The account's last finished game session.</summary>
    public DateTimeOffset? LastGameStartedAt { get; init; }
    public DateTimeOffset? LastGameStoppedAt { get; init; }
    /// <summary>VRChat last started in desktop mode on that PC (the original's isGameNoVR).</summary>
    public bool GameNoVr { get; init; }
    /// <summary>Whether SteamVR runs on the connected PC (the original's isSteamVRRunning).</summary>
    public bool SteamVrRunning { get; init; }
    /// <summary>Nobody wears the headset (its proximity sensor), while the agent's OpenVR is active.</summary>
    public bool HmdAfk { get; init; }
    /// <summary>
    /// What the running VRChat on the connected PC, or else the one that ran there last, was started with,
    /// as its agent read it from the game's process (the original's GetVRChatLaunchArguments). Empty when
    /// not known. Shown in the launch options; never sent back to a PC.
    /// </summary>
    public string LastLaunchArguments { get; init; } = "";
    /// <summary>What the connected PC's agent does: launch, open_instance, folders, cache and so on.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    /// <summary>windows or linux.</summary>
    public string? Os { get; init; }
    /// <summary>Where VRChat keeps its files on the connected PC.</summary>
    public DesktopFolders? Folders { get; init; }
}

public sealed record DesktopFolders(string AppData, string Photos, string Screenshots, string Cache, string UgcPhotos, string CrashDumps);

/// <summary>The game session times of the PC an account played on last.</summary>
public sealed record DesktopSessionTimes(DateTimeOffset? GameStartedAt, DateTimeOffset? LastGameStartedAt, DateTimeOffset? LastGameStoppedAt, bool GameNoVr);

/// <summary>Who the game log says is in the game's instance besides the account, and when the account joined it.</summary>
public sealed record GameInstancePlayers(List<string> PlayerIds, DateTimeOffset? JoinedAt);

/// <summary>
/// The agent on the PC an account plays on: which connected agent that is, asking it to do
/// something, and what this server keeps for it (the registry backups, the custom tags programs
/// on the PC set, the game's instance by its log). The endpoints are in API/Controller/Desktop.
/// </summary>
public sealed class AccountDesktop(VrcxContext db, DesktopClients desktops, RegistryBackups registryBackups, PhotonService photon, AccountAutomation automation)
{
    /// <summary>The Photon lobby of the account's PC, empty while no Photon logger has run there.</summary>
    public PhotonSnapshot PhotonLobby(string accountId) =>
        photon.Snapshot(accountId);

    /// <summary>The location the game log says the game is in, or null when it is in none.</summary>
    public Task<string?> GameLocationAsync(string accountId, CancellationToken ct) => automation.GameLocationAsync(accountId, ct);

    /// <summary>Backs up the PC's registry now under a name (the original's backupVrcRegistry).</summary>
    public async Task<Result<VrchatRegistryBackup>> BackUpRegistryAsync(string accountId, string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return AgentError.NotConfirmed;
        if (await FindAsync(accountId, ct) is not { } pc) return DesktopError.NotConnected;
        if (!pc.Can(Capability.Registry)) return AgentError.Unsupported;
        var read = await registryBackups.ReadAsync(pc, ct);
        if (read.Missing) return AgentError.NotFound(read.Error);
        if (read.Data is null) return DesktopError.ActionFailed(read.Error);
        return await KeepRegistryBackupAsync(accountId, name, read.Data, ct);
    }

    /// <summary>
    /// The original's checkAutoBackupRestoreVrcRegistry: whether VRChat's registry is gone and the
    /// backups should be offered; otherwise an auto backup is made when due.
    /// </summary>
    public async Task<bool> CheckRegistryBackupsAsync(string accountId, CancellationToken ct) =>
        await FindAsync(accountId, ct) is { } pc && pc.Can(Capability.Registry) && await registryBackups.CheckAsync(accountId, pc, ct);

    /// <summary>
    /// The connected PC that is this account's: of several, the one its game runs on, else the one that
    /// connected last. Without one, an app whose log has not named an account yet, unless the account plays
    /// on another account's PC: that one's folders, cache and pipe are its owner's, and an unrelated PC is
    /// not where the account is.
    /// </summary>
    public async Task<DesktopClient?> FindAsync(string accountId, CancellationToken ct)
    {
        var connected = desktops.ConnectedIds;
        if (connected.Count == 0) return null;
        var known = await db.GameLogClients.AsNoTracking()
            .Where(c => connected.Contains(c.ClientId))
            .OrderByDescending(c => c.LastSeenAt).ThenBy(c => c.ClientId)
            .Select(c => new { c.ClientId, c.AccountId })
            .ToListAsync(ct);
        var clientId = desktops.SelectClient(accountId, connected, known.Select(c => (c.ClientId, c.AccountId)).ToList());
        return clientId is null ? null : desktops.Get(clientId);
    }

    /// <summary>Relays one action to the account's PC and answers the JSON it said (nothing for an action with no answer), or the problem matching its status.</summary>
    public async Task<Result<string?>> RequestAsync(string accountId, Capability capability, ClientAction action, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (await FindAsync(accountId, ct) is not { } desktop) return DesktopError.NotConnected;
        return await RequestAsync(desktop, capability, action, ct, timeout);
    }

    /// <summary>
    /// Hands an instance to the VRChat running on the account's PC (the original's tryOpenInstanceInVrc).
    /// Refused while another account's client runs there too, since that one may be the one to take the
    /// link; the web client then sends the self invite it falls back to, which only this account gets.
    /// </summary>
    public async Task<Result<string?>> OpenInstanceAsync(string accountId, string launchUrl, CancellationToken ct)
    {
        if (await FindAsync(accountId, ct) is not { } desktop) return DesktopError.NotConnected;
        if (desktop.Can(Capability.OpenInstance) && desktops.OthersPlayOn(desktop.ClientId, accountId)) return DesktopError.OtherAccountRunning;
        return await RequestAsync(desktop, Capability.OpenInstance, new ClientAction { OpenInstance = new OpenInstanceInGame { LaunchUrl = launchUrl } }, ct, null);
    }

    private async Task<Result<string?>> RequestAsync(DesktopClient desktop, Capability capability, ClientAction action, CancellationToken ct, TimeSpan? timeout)
    {
        if (!desktop.Can(capability)) return AgentError.Unsupported;

        var result = await desktops.RequestAsync(desktop.ClientId, action, ct, timeout);
        return result?.Status switch
        {
            null => DesktopError.NoAnswer,
            ActionStatus.Ok => result.Json,
            ActionStatus.Unsupported => AgentError.Unsupported,
            ActionStatus.NotConfirmed => AgentError.NotConfirmed,
            ActionStatus.NotFound => AgentError.NotFound(result.Error),
            ActionStatus.GameRunning => DesktopError.GameRunning,
            _ => DesktopError.ActionFailed(result.Error),
        };
    }

    /// <summary>
    /// Sends one action to the account's PC without waiting for an answer, when it is connected and
    /// does that kind of action. False when nothing was sent.
    /// </summary>
    public async Task<bool> PostAsync(string accountId, Capability capability, ClientAction action, CancellationToken ct)
    {
        if (await FindAsync(accountId, ct) is not { } desktop || !desktop.Can(capability)) return false;
        await desktops.PostAsync(desktop.ClientId, action, ct);
        return true;
    }

    public async Task<DesktopStatusResponse> StatusAsync(string accountId, CancellationToken cancellationToken)
    {
        var pc = await FindAsync(accountId, cancellationToken);
        // The session times of the PC this account played on last (connected or not).
        var times = await SessionTimesAsync(accountId, pc?.ClientId, cancellationToken);
        var running = pc?.GameRunning ?? false;
        return new DesktopStatusResponse
        {
            Connected = pc is not null, ClientId = pc?.ClientId, ClientName = pc?.ClientName, GameRunning = running,
            GameStartedAt = running ? times?.GameStartedAt : null,
            LastGameStartedAt = times?.LastGameStartedAt, LastGameStoppedAt = times?.LastGameStoppedAt,
            GameNoVr = times?.GameNoVr ?? false,
            SteamVrRunning = pc?.SteamVrRunning ?? false,
            HmdAfk = pc?.HmdAfk ?? false,
            LastLaunchArguments = pc?.LaunchArguments ?? "",
            Capabilities = pc?.Capabilities ?? [],
            Os = pc?.Os,
            Folders = pc?.Folders is { } f ? new DesktopFolders(f.AppData, f.Photos, f.Screenshots, f.Cache, f.UgcPhotos, f.CrashDumps) : null,
        };
    }

    /// <summary>The session times of the PC this account played on last, connected or not; <paramref name="connectedClientId"/> wins when given.</summary>
    public Task<DesktopSessionTimes?> SessionTimesAsync(string accountId, string? connectedClientId, CancellationToken ct) =>
        db.GameLogClients.AsNoTracking()
            .Where(c => c.AccountId == accountId || (connectedClientId != null && c.ClientId == connectedClientId))
            .OrderByDescending(c => connectedClientId != null && c.ClientId == connectedClientId).ThenByDescending(c => c.LastSeenAt)
            .Select(c => new DesktopSessionTimes(c.GameStartedAt, c.LastGameStartedAt, c.LastGameStoppedAt, c.GameNoVr))
            .FirstOrDefaultAsync(ct);

    /// <summary>Everyone the game log has in an instance right now besides the account, and when the account joined (the original's lastLocation.date).</summary>
    public async Task<GameInstancePlayers> PlayersInAsync(string accountId, string location, CancellationToken ct)
    {
        var ids = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.InstanceLocation == location && v.LeftAt == null && v.Source == VisitSource.GameLog && v.UserId != accountId)
            .Select(v => v.UserId).Distinct().ToListAsync(ct);
        var joinedAt = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.InstanceLocation == location && v.LeftAt == null && v.Source == VisitSource.GameLog && v.UserId == accountId)
            .OrderByDescending(v => v.JoinedAt).Select(v => (DateTimeOffset?)v.JoinedAt).FirstOrDefaultAsync(ct);
        return new GameInstancePlayers(ids, joinedAt);
    }

    /// <summary>The account's custom user tags (the original's customUserTags), by user.</summary>
    public Task<CustomTagResponse[]> CustomTagsAsync(string accountId, CancellationToken ct) =>
        db.CustomUserTags.AsNoTracking().Where(t => t.OwnerUserId == accountId)
            .OrderBy(t => t.UserId)
            .Select(t => new CustomTagResponse(t.UserId, t.Tag, t.Colour))
            .ToArrayAsync(ct);

    /// <summary>The account's registry backups, newest first.</summary>
    public Task<List<VrchatRegistryBackup>> RegistryBackupsAsync(string accountId, CancellationToken ct) =>
        db.VrchatRegistryBackups.AsNoTracking().Where(b => b.AccountId == accountId).OrderByDescending(b => b.CreatedAt).ToListAsync(ct);

    public Task<VrchatRegistryBackup?> RegistryBackupAsync(string accountId, long id, CancellationToken ct) =>
        db.VrchatRegistryBackups.AsNoTracking().FirstOrDefaultAsync(b => b.AccountId == accountId && b.Id == id, ct);

    /// <summary>Keeps what the PC's registry held under a name.</summary>
    public async Task<VrchatRegistryBackup> KeepRegistryBackupAsync(string accountId, string name, System.Text.Json.JsonDocument data, CancellationToken ct)
    {
        var backup = new VrchatRegistryBackup { AccountId = accountId, Name = name.Trim(), CreatedAt = DateTimeOffset.UtcNow, Data = data };
        db.VrchatRegistryBackups.Add(backup);
        await db.SaveChangesAsync(ct);
        return backup;
    }

    public Task ForgetRegistryBackupAsync(string accountId, long id, CancellationToken ct) =>
        db.VrchatRegistryBackups.Where(b => b.AccountId == accountId && b.Id == id).ExecuteDeleteAsync(ct);
}
