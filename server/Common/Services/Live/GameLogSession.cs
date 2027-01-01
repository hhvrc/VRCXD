using VRCX.Common.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Services.Live;

/// <summary>
/// What one VRChat client is in the middle of, as the log it writes says: which account plays there,
/// which instance it is in and who is with it. Every client writes a log of its own, so two running
/// on one PC, in the same account or in two, never share any of this (upstream #1989).
/// </summary>
public sealed class GameLogStream
{
    /// <summary>The log's file name; empty while no line has named it (an older agent, or a state stored before logs were kept apart).</summary>
    public string FileName { get; set; } = "";
    /// <summary>The usr_ id the game authenticated as (from the User Authenticated log line).</summary>
    public string? AccountId { get; set; }
    /// <summary>The instances row the client is currently in, if any.</summary>
    public string? CurrentInstanceLocation { get; set; }
    /// <summary>When it entered that instance.</summary>
    public DateTimeOffset? EnteredAt { get; set; }
    /// <summary>When the account's own join was logged there, until the end of the batch hands it to the safe avatar. Only set for an account that has one.</summary>
    public DateTimeOffset? OwnJoinAt { get; set; }
    /// <summary>Who this log has in the instance besides the account itself, so that leaving in one client does not remove them from another's.</summary>
    public HashSet<string> Present { get; private init; } = new(StringComparer.Ordinal);
    /// <summary>The client started in desktop mode (true) or with OpenVR (false); null until its log says.</summary>
    public bool? NoVr { get; set; }
    /// <summary>The client quit or is gone. A log that says it is somewhere again is running again.</summary>
    public bool Ended { get; set; }
    /// <summary>Its account turned the game log off, as the last batch found it.</summary>
    public bool LogOff { get; set; }
    /// <summary>The original skipped a resource load repeating the previous URL.</summary>
    public string? LastResourceLoadUrl { get; set; }
    /// <summary>The video last stored: the same one again (a world re-logging it) is not a new play.</summary>
    public string? LastVideoUrl { get; set; }
    /// <summary>
    /// The original's lastLocationAvatarList: the avatar each player in the instance was last seen in,
    /// by display name, so only a change (not the first sighting or a repeat) is stored.
    /// </summary>
    public Dictionary<string, string> AvatarsByName { get; private init; } = new(StringComparer.Ordinal);
    /// <summary>The world's ProTV nowplaying producers (the original's nowPlayingSpec handler).</summary>
    public NowPlayingProducers NowPlaying { get; private init; } = new();

    public GameLogStream Copy() => new()
    {
        FileName = FileName, AccountId = AccountId, CurrentInstanceLocation = CurrentInstanceLocation, EnteredAt = EnteredAt, OwnJoinAt = OwnJoinAt,
        Present = new(Present, StringComparer.Ordinal), NoVr = NoVr, Ended = Ended, LogOff = LogOff, LastResourceLoadUrl = LastResourceLoadUrl,
        LastVideoUrl = LastVideoUrl, AvatarsByName = new(AvatarsByName, StringComparer.Ordinal), NowPlaying = NowPlaying,
    };
}

/// <summary>
/// One game-log-shipping client (one PC that runs VRChat): the logs of the VRChat clients on it and
/// how far they have been stored. Mirrors the game_log_clients row; kept in memory by the websocket
/// connection between batches.
/// <para>
/// What the PC as a whole does (its owner's settings and notifications, Discord, the pipe, the
/// overlay) follows one client, the <see cref="Primary"/>. Unless the PC explicitly prefers another running account, it is its first client's
/// account's, and stays so while that client runs: a second one signing in to another account does
/// not take the PC over. Of that account's clients the one that entered its instance last speaks,
/// as <see cref="VRCX.Common.Features.Locations.CurrentLocations"/> places the account.
/// </para>
/// </summary>
public sealed class GameLogSession
{
    /// <summary>Ended logs remembered, for the lines VRChat still writes after its quit.</summary>
    private const int KeptLogs = 16;

    private string? _accountId;

    public required string ClientId { get; init; }
    public string? ClientName { get; set; }
    /// <summary>The PC's connection in <see cref="DesktopClients"/>, which a reconnect replaces while this one may still be busy.</summary>
    public object? Connection { get; init; }
    /// <summary>
    /// The agent names each line's log, sends several at once and says when one is closed. An older
    /// one sends log after log, and everything goes to one state.
    /// </summary>
    public bool ConcurrentLogs { get; init; }
    public string? PreferredGameAccount { get; init; }
    public DateTimeOffset? LastEntryAt { get; set; }
    /// <summary>Whether VRChat runs on the PC, as its GameState last said; null until it has.</summary>
    public bool? GameRunning { get; set; }
    /// <summary>The Photon logger runs on this PC: its stream, not the log, tells avatar changes and portals.</summary>
    public bool PhotonLogger { get; set; }
    /// <summary>The PC was told something plays, so a stop has to be sent.</summary>
    public bool PieShown { get; set; }
    /// <summary>
    /// Where the client was whose log closed without a quit, until a client goes somewhere or quits: the
    /// agent may say so before it says that no game runs, and a crashed game is started again there.
    /// </summary>
    public string? CrashedIn { get; set; }
    /// <summary>The unknown-line warning went out on this connection already.</summary>
    public bool WarnedUnknownEntry { get; set; }

    /// <summary>The logs, the one that came first first.</summary>
    public List<GameLogStream> Logs { get; private set; } = [];

    public IEnumerable<GameLogStream> Running => Logs.Where(l => !l.Ended);

    /// <summary>The account the PC is, the last one it was while none plays.</summary>
    public string? AccountId
    {
        get => PreferredGameAccount is { Length: > 0 } preferred && Running.Any(l => l.AccountId == preferred)
            ? preferred : Running.FirstOrDefault(l => l.AccountId is not null)?.AccountId ?? _accountId;
        set => Unnamed().AccountId = _accountId = value;
    }

    /// <summary>The instance of the <see cref="Primary"/> client.</summary>
    public string? CurrentInstanceLocation
    {
        get => Primary?.CurrentInstanceLocation;
        set => Unnamed().CurrentInstanceLocation = value;
    }

    /// <summary>The client that speaks for the PC; null when none runs.</summary>
    public GameLogStream? Primary
    {
        get
        {
            var account = AccountId;
            return Running.OrderByDescending(l => l.AccountId == account).ThenByDescending(l => l.CurrentInstanceLocation is not null)
                .ThenByDescending(l => l.EnteredAt).FirstOrDefault();
        }
    }

    /// <summary>Takes the account a stored row names, before any log says who plays.</summary>
    public void Resume(string? accountId, IEnumerable<GameLogStream> logs)
    {
        _accountId = accountId;
        Logs = [.. logs];
    }

    /// <summary>The state of the log a line is from, null when it is not known yet.</summary>
    public GameLogStream? Find(string fileName) => ConcurrentLogs && fileName.Length > 0
        ? Logs.Find(l => l.FileName == fileName) ?? Logs.Find(l => l.FileName.Length == 0)
        : Logs.Find(l => l.FileName.Length == 0) ?? Primary;

    /// <summary>
    /// The state of the log a line is from. A new log continues in the PC's account until it names
    /// its own, as its sign-in line may be from before the resume point; not while another client
    /// runs, since nothing then says whose of the two it is.
    /// </summary>
    public GameLogStream LogOf(string fileName)
    {
        if (!ConcurrentLogs) fileName = "";
        if (Find(fileName) is { } known)
        {
            if (known.FileName.Length == 0) known.FileName = fileName;
            return known;
        }
        if (Logs.Count >= KeptLogs && Logs.Find(l => l.Ended) is { } oldest) Logs.Remove(oldest);
        var log = new GameLogStream { FileName = fileName, AccountId = Running.Any() ? null : AccountId };
        Logs.Add(log);
        return log;
    }

    /// <summary>
    /// The log whose world lines count where two clients stand in the same instance: both write
    /// down the same videos, portals and stickers. The one that came first; false for the others.
    /// </summary>
    public bool TellsOfWorld(GameLogStream log) =>
        log.CurrentInstanceLocation is null || Running.First(l => l == log || l.CurrentInstanceLocation == log.CurrentInstanceLocation) == log;

    /// <summary>
    /// Remembers whose PC it is for when no client runs. Also done as each client ends: two that end in one
    /// batch leave the PC to the one that ended last, whose <see cref="CrashedIn"/> it is too.
    /// </summary>
    public void Settle() => _accountId = AccountId;

    /// <summary>The running logs as the game_log_clients row keeps them for a reconnect.</summary>
    public List<OpenGameLog> OpenLogs() =>
        [.. Running.Where(l => l.AccountId is not null || l.CurrentInstanceLocation is not null)
            .Select(l => new OpenGameLog { FileName = l.FileName, AccountId = l.AccountId, Location = l.CurrentInstanceLocation, EnteredAt = l.EnteredAt, NoVr = l.NoVr, Present = [.. l.Present.Order(StringComparer.Ordinal)] })];

    /// <summary>Where the PC's clients are, the last to enter first, for <see cref="DesktopClients"/>.</summary>
    public IReadOnlyList<PlayedInstance> Playing() =>
        [.. Running.OrderByDescending(l => l.EnteredAt).Select(l => new PlayedInstance(l.AccountId, l.CurrentInstanceLocation, new HashSet<string>(l.Present, StringComparer.Ordinal), l.LogOff))];

    public (string? AccountId, DateTimeOffset? LastEntryAt, List<GameLogStream> Logs) Snapshot() =>
        (_accountId, LastEntryAt, [.. Logs.Select(l => l.Copy())]);

    public void Restore((string? AccountId, DateTimeOffset? LastEntryAt, List<GameLogStream> Logs) state) =>
        (_accountId, LastEntryAt, Logs) = (state.AccountId, state.LastEntryAt, state.Logs);

    private GameLogStream Unnamed()
    {
        if (Primary is { } primary) return primary;
        var log = new GameLogStream();
        Logs.Add(log);
        return log;
    }
}
