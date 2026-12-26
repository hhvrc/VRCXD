using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Features.Avatars;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Live;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Services.Live;

/// <summary>What a batch produced: how many lines were understood, and what the client should do now.</summary>
public sealed record GameLogBatchResult(int Accepted, IReadOnlyList<ClientAction> Actions);

/// <summary>
/// Turns the desktop app's parsed log lines into rows: the PC's own instance visits
/// (source game_log) from "Entering Room"/"Joining", other players' visits from
/// OnPlayerJoined/OnPlayerLeft, video plays, portal spawns, sticker spawns and Udon resource
/// loads. Lines the schema has no home for (api-request, avatar change, screenshots, ...) are
/// counted as understood and dropped.
/// </summary>
public sealed partial class GameLogIngestor(
    IDbContextFactory<VrcxContext> dbFactory,
    VrchatStore store,
    IGameClientState clientState,
    ILiveEventBus bus,
    YouTubeLookup youTube,
    ILogger<GameLogIngestor> logger,
    DesktopClients desktops,
    SafeAvatarSwitcher safeAvatars,
    TimeProvider time)
{
    /// <summary>Loads (or creates) the client's game_log_clients row into the session, so a reconnect continues where it left off.</summary>
    public async Task ResumeAsync(GameLogSession session, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var row = await ClientRowAsync(db, session, ct);
        row.LastSeenAt = now;

        session.Resume(row.AccountId, row.OpenLogs.Select(l =>
        {
            var log = new GameLogStream { FileName = l.FileName, AccountId = l.AccountId, CurrentInstanceLocation = l.Location, EnteredAt = l.EnteredAt, NoVr = l.NoVr };
            log.Present.UnionWith(l.Present);
            return log;
        }));
        // A preference can change between connections without another line being written.
        row.AccountId = session.AccountId;
        await db.SaveChangesAsync(ct);
        if (session.Logs.Count == 0)
        {
            // A row from before the logs were kept in it. If Redis lost the instance too, the
            // account's open game log visit says the same thing.
            var live = await clientState.GetAsync(session.ClientId, ct);
            var location = live is not null
                ? live.CurrentInstanceLocation
                : await db.InstanceVisits.AsNoTracking().OpenGameLogStays()
                    .Where(v => v.UserId == row.AccountId).OrderByDescending(v => v.JoinedAt)
                    .Select(v => v.InstanceLocation).FirstOrDefaultAsync(ct);
            if (location is not null) session.Logs.Add(new GameLogStream { AccountId = row.AccountId, CurrentInstanceLocation = location });
        }
        desktops.SetPlaying(session.ClientId, session.Connection, session.Playing());
        await clientState.SetAsync(session.ClientId, new GameClientLive(session.CurrentInstanceLocation, now), ct);
        // A point an earlier version left in the future would still hold the agent back.
        session.LastEntryAt = ClampResume(row.LastEntryAt);
    }

    /// <summary>Stores a batch of parsed log lines in one unit of work and publishes what changed. Returns how many entries were understood and the actions to send back.</summary>
    public async Task<GameLogBatchResult> HandleBatchAsync(GameLogSession session, IReadOnlyList<LogEntry> entries, CancellationToken ct)
    {
        var result = await StoreBatchAsync(session, entries, ct);
        TellSafeAvatars(session);
        return result;
    }

    /// <summary>
    /// Says where the PC's clients are now and which of them just entered, once the whole batch is stored:
    /// an instance the batch only passed through does not count. The swap does not run in here.
    /// A replaced connection that is still working through what it had received says nothing, as with
    /// <see cref="DesktopClients.SetPlaying"/>: where it thinks the clients are would give up, or
    /// take the place of, the swap the new connection asked for.
    /// </summary>
    private void TellSafeAvatars(GameLogSession session)
    {
        var current = desktops.IsCurrent(session.ClientId, session.Connection);
        if (current)
            safeAvatars.Playing(session.ClientId, [.. session.Running
                .Where(l => !l.LogOff && l.AccountId is not null && l.CurrentInstanceLocation is not null)
                .Select(l => new AccountStay(l.AccountId!, l.CurrentInstanceLocation!))]);
        foreach (var log in session.Logs)
        {
            if (current && log is { Ended: false, LogOff: false, OwnJoinAt: { } joined, AccountId: { } account, CurrentInstanceLocation: { } here })
                safeAvatars.Entered(session.ClientId, account, here, log.EnteredAt ?? joined, joined);
            log.OwnJoinAt = null;
        }
    }

    private async Task<GameLogBatchResult> StoreBatchAsync(GameLogSession session, IReadOnlyList<LogEntry> entries, CancellationToken ct)
    {
        var before = session.Snapshot();
        try
        {
            return await ApplyAsync(session, entries, new Repeats(), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
        {
            // The database is briefly unreachable. Not acknowledging is right: the connection drops
            // and the app sends the batch again once it reconnects.
            session.Restore(before);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Some row in the batch is already stored (a resent batch, or the same video twice in one
            // second), or one line cannot be stored at all. The rest must not be lost with it, and an
            // unacknowledged batch is sent again forever, stopping everything after it: start over one
            // line at a time, so only the lines already stored, or that fail, are skipped.
            if (ex is DbUpdateException dup && IsDuplicate(dup))
                logger.LogDebug(ex, "Game-log batch from {Client} contained rows already stored; storing it line by line", session.ClientId);
            else
                logger.LogWarning(ex, "Game-log batch from {Client} could not be stored whole; storing it line by line", session.ClientId);
            session.Restore(before);
            var accepted = 0;
            var actions = new List<ClientAction>();
            var repeats = new Repeats();
            foreach (var entry in entries)
            {
                try
                {
                    var result = await ApplyAsync(session, [entry], repeats, ct);
                    accepted += result.Accepted;
                    actions.AddRange(result.Actions);
                }
                catch (DbUpdateException single) when (IsDuplicate(single))
                {
                    // Already stored; what the line says about the session still holds.
                    accepted++;
                    AdvanceResume(session, entry);
                }
                catch (Exception transient) when (!ct.IsCancellationRequested && IsTransient(transient))
                {
                    // An outage mid-way: lines stored so far stay, the rest come again with the resend.
                    logger.LogWarning(transient, "Database unavailable while storing a game-log batch from {Client}; it will be resent", session.ClientId);
                    throw;
                }
                catch (Exception bad) when (!ct.IsCancellationRequested)
                {
                    // Lost on its own rather than holding up every line after it.
                    logger.LogError(bad, "Skipped a game-log line from {Client} that could not be stored: {Line}", session.ClientId, entry.ToString());
                    GameLogMetrics.SkippedLines.Add(1);
                    AdvanceResume(session, entry);
                }
            }
            return new GameLogBatchResult(accepted, actions);
        }
    }

    private void AdvanceResume(GameLogSession session, LogEntry entry)
    {
        if (ResumeTime(entry) is { } at && (session.LastEntryAt is null || at > session.LastEntryAt)) session.LastEntryAt = at;
    }

    /// <summary>
    /// How often each event or spawn has come up in the batch being stored. These rows have no natural
    /// key (two portals in one second are two rows), so a resent batch is recognised by count: the n-th
    /// identical row of a batch is stored only while fewer than n are stored already.
    /// <para>
    /// The count starts again with every batch, so this is only right while all the identical rows of
    /// one second come in one batch. The agent keeps a second whole (agent/src/live.rs, batches). An
    /// agent older than that may cut a batch between two identical rows of one second; the second
    /// of them is then the first of its batch, one such row is stored already, and it is taken for
    /// a resend and dropped. A resent batch is never stored twice by this, whichever agent sent it.
    /// </para>
    /// <para>
    /// Counted per log: two clients in one instance both write down the same event, which is one row.
    /// </para>
    /// </summary>
    private sealed class Repeats
    {
        private readonly Dictionary<(string FileName, RowKey Key), int> _seen = [];
        private readonly Dictionary<RowKey, int> _most = [];

        /// <summary>How often this log has had the row in this batch, and the most any log had it before.</summary>
        public (int Count, int Before) Next(GameLogStream log, RowKey key)
        {
            var n = _seen.GetValueOrDefault((log.FileName, key)) + 1;
            _seen[(log.FileName, key)] = n;
            var most = _most.GetValueOrDefault(key);
            _most[key] = Math.Max(most, n);
            return (n, most);
        }
    }

    /// <summary>
    /// What makes two rows without a natural key the same row: the table (also the live event's kind),
    /// the time, the instance and up to two values of the row (an event's text; an avatar change's
    /// player and avatar; a sticker's player and inventory id).
    /// </summary>
    private readonly record struct RowKey(string Table, DateTimeOffset At, string? Instance, string? First = null, string? Second = null);

    /// <summary>
    /// An error that may not happen on a second try: the database unreachable, restarting or timing out.
    /// Only errors that fail the same way every time (bad data, a constraint, the server's own code) may
    /// cost a line; anything else must leave the batch unacknowledged so it is sent again.
    /// </summary>
    private static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case Microsoft.Data.Sqlite.SqliteException sqlite:
                    // A busy writer, an I/O error or a full disk must leave the batch for
                    // the agent to resend. Only size, constraint and type errors follow the line.
                    return sqlite.SqliteErrorCode is not (18 or 19 or 20);
                case Npgsql.PostgresException pg:
                    // 22: data exception, 23: integrity constraint. Everything else (57P: shutting down,
                    // 08: connection, 53: out of resources, 40: serialization) may pass on retry.
                    return !(pg.SqlState.StartsWith("22", StringComparison.Ordinal) || pg.SqlState.StartsWith("23", StringComparison.Ordinal));
                case Npgsql.NpgsqlException:
                case TimeoutException:
                case System.Net.Sockets.SocketException:
                case System.IO.IOException:
                    return true;
            }
        }
        return false;
    }

    private static void ResetNowPlaying(GameLogSession session, GameLogStream log, List<ServerEvent> published)
    {
        if (!log.NowPlaying.HasProducer) return;
        log.NowPlaying.Reset();
        if (SpeaksForAccount(session, log)) published.Add(LiveEvents.NowPlayingSpecCleared(log.AccountId));
    }

    /// <summary>An account has one Now Playing: of its two clients on the PC, only the primary one sets it while any runs.</summary>
    private static bool SpeaksForAccount(GameLogSession session, GameLogStream log) => session.Primary is not { } primary || log == primary || log.AccountId != session.AccountId;

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>JavaScript's decodeURI: escapes decoded except those of reserved characters.</summary>
    internal static string DecodeUri(string url)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains('%')) return url;
        try
        {
            return System.Text.RegularExpressions.Regex.Replace(url, "(%[0-9A-Fa-f]{2})+", m =>
            {
                var decoded = Uri.UnescapeDataString(m.Value);
                var kept = new System.Text.StringBuilder();
                // Reserved characters and '#' stay escaped, as decodeURI leaves them.
                if (decoded.Contains('\uFFFD')) return m.Value;
                foreach (var ch in decoded)
                    kept.Append(";/?:@&=+$,#".Contains(ch) ? $"%{(int)ch:X2}" : ch.ToString());
                return kept.ToString();
            });
        }
        catch (Exception)
        {
            return url;
        }
    }

    /// <summary>The PC's game_log_clients row, added when it has none, with the name it goes by now.</summary>
    private async Task<GameLogClient> ClientRowAsync(VrcxContext db, GameLogSession session, CancellationToken ct)
    {
        var row = await db.GameLogClients.FindAsync([session.ClientId], ct);
        if (row is null)
        {
            var now = time.GetUtcNow();
            row = new GameLogClient { ClientId = session.ClientId, FirstSeenAt = now, LastSeenAt = now };
            db.GameLogClients.Add(row);
        }
        row.ClientName = session.ClientName ?? row.ClientName;
        return row;
    }

    /// <summary>
    /// A line logged within <paramref name="within"/> (five minutes unless said) of now, not one read
    /// while catching up on old log: only a fresh line may act on the PC or tell the page.
    /// </summary>
    private bool IsFresh(DateTimeOffset at, TimeSpan? within = null) => time.GetUtcNow() - at < (within ?? TimeSpan.FromMinutes(5));

    private static bool IsDuplicate(DbUpdateException ex) => ex.InnerException is
        Npgsql.PostgresException { SqlState: "23505" } or
        Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 1555 or 2067 };

    /// <summary>
    /// The time a line moves the resume point to. A Udon exception's continuation lines carry no time of
    /// their own (older desktop apps stamp them with the moment they were read), so they never move it:
    /// during catch-up that would jump the resume point past everything not yet read.
    /// </summary>
    private DateTimeOffset? ResumeTime(LogEntry entry) =>
        entry.EntryCase == LogEntry.EntryOneofCase.UdonException ? null : ClampResume(entry.CreatedAt?.ToDateTimeOffset());

    /// <summary>How far ahead of the server's clock a line may be stamped (a PC clock a little fast) and still move the resume point.</summary>
    private static readonly TimeSpan ResumeTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The agent skips every line before the resume point as "already stored", and VRChat stamps its log
    /// in the PC's local time. A clock or zone that was wrong and then put right would leave the point in
    /// the future, and the next restart would skip every real line until then. So the point never passes
    /// the server's now plus a tolerance. The rows keep the time the agent gave them.
    /// </summary>
    private DateTimeOffset? ClampResume(DateTimeOffset? at)
    {
        if (at is not { } value) return null;
        var limit = time.GetUtcNow() + ResumeTolerance;
        if (value <= limit) return value;
        GameLogMetrics.ResumeClamped.Add(1);
        return limit;
    }

    /// <summary>VRChat's own id shapes: usr_ and a GUID, or the ten characters of the oldest accounts. Loose on the GUID's digits, strict on what may appear and how long.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^(usr_[0-9A-Za-z_\-]{1,64}|[0-9A-Za-z_\-]{10})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UserIdShape();

    /// <summary>
    /// What a batch will look up for its players, read in a few queries before its lines are applied:
    /// their user rows, their open game-log stays and the stays they joined within the batch's time
    /// span (the resend check), and who goes by each name the batch mentions without an id. Each line
    /// then asks these instead of the database. A key or name not loaded here still goes to the
    /// database, as before.
    /// </summary>
    private sealed class BatchLookups
    {
        private HashSet<string> _visitsOf = new(StringComparer.Ordinal);
        private DateTimeOffset _from = DateTimeOffset.MaxValue;
        private DateTimeOffset _to = DateTimeOffset.MinValue;
        private Dictionary<string, string?> _byName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _storedTables = new(StringComparer.Ordinal);
        private readonly Dictionary<RowKey, int> _stored = [];
        private readonly Dictionary<string, Dictionary<string, string>> _namesInInstance = new(StringComparer.Ordinal);

        /// <summary>Every open game-log stay of this user is tracked by the context.</summary>
        public bool OpenVisitsLoaded(string userId) => _visitsOf.Contains(userId);

        /// <summary>Every stay this user joined at <paramref name="at"/> is tracked by the context.</summary>
        public bool JoinsLoaded(string userId, DateTimeOffset at) =>
            // A time finer than Postgres keeps (microseconds) compares differently there; ask it.
            _visitsOf.Contains(userId) && at >= _from && at <= _to && at.UtcTicks % 10 == 0;

        /// <summary>
        /// How many rows like this one are stored already, from the rows of the batch's time span read
        /// up front; null when they were not read, so the caller asks the database.
        /// </summary>
        public int? StoredCount(RowKey key) =>
            // A time finer than Postgres keeps (microseconds) compares differently there; ask it.
            _storedTables.Contains(key.Table) && key.At >= _from && key.At <= _to && key.At.UtcTicks % 10 == 0
                ? _stored.GetValueOrDefault(key)
                : null;

        /// <summary>The newest stored user with this name, when the batch named them; false when it did not.</summary>
        public bool TryGetByName(string name, out string? userId) => _byName.TryGetValue(name, out userId);

        public static async Task<BatchLookups> LoadAsync(VrcxContext db, GameLogSession session, IReadOnlyList<LogEntry> entries, CancellationToken ct)
        {
            var lookups = new BatchLookups();
            HashSet<string> ids = [with(StringComparer.Ordinal)];
            HashSet<string> names = [with(StringComparer.Ordinal)];
            if (session.AccountId is { } account) ids.Add(account);
            ids.UnionWith(session.Running.Select(l => l.AccountId).OfType<string>());
            foreach (var entry in entries)
            {
                if (entry.CreatedAt?.ToDateTimeOffset() is { } at)
                {
                    if (at < lookups._from) lookups._from = at;
                    if (at > lookups._to) lookups._to = at;
                }
                switch (entry.EntryCase)
                {
                    case LogEntry.EntryOneofCase.UserAuthenticated when entry.UserAuthenticated.UserId.Length > 0:
                        ids.Add(entry.UserAuthenticated.UserId);
                        break;
                    case LogEntry.EntryOneofCase.PlayerJoined:
                    case LogEntry.EntryOneofCase.PlayerLeft:
                        var player = entry.EntryCase == LogEntry.EntryOneofCase.PlayerJoined ? entry.PlayerJoined : entry.PlayerLeft;
                        if (player.UserId.Length > 0) ids.Add(player.UserId);
                        else if (player.DisplayName.Length > 0) names.Add(player.DisplayName);
                        break;
                    case LogEntry.EntryOneofCase.StickerSpawn when entry.StickerSpawn.UserId.Length > 0:
                        ids.Add(entry.StickerSpawn.UserId);
                        break;
                    case LogEntry.EntryOneofCase.VideoPlay when entry.VideoPlay.DisplayName.Length > 0:
                        names.Add(entry.VideoPlay.DisplayName);
                        break;
                    case LogEntry.EntryOneofCase.AvatarChange when entry.AvatarChange.DisplayName.Length > 0:
                        names.Add(entry.AvatarChange.DisplayName);
                        break;
                    case LogEntry.EntryOneofCase.Vrcx when MediaParsers.ParseVrcxLine(entry.Vrcx.Text) is { DisplayName: { Length: > 0 } name }:
                        names.Add(name);
                        break;
                }
            }

            // Postgres keeps microseconds: widen the span so a time it rounds still falls inside.
            var (from, to) = lookups._from <= lookups._to
                ? (lookups._from.AddTicks(-10), lookups._to.AddTicks(10))
                : (DateTimeOffset.MaxValue, DateTimeOffset.MinValue);
            if (ids.Count > 0)
            {
                await VrchatStore.PreloadUsersAsync(db, ids, ct);
                var list = ids.ToList();
                await db.InstanceVisits
                    .Where(v => list.Contains(v.UserId) && v.Source == VisitSource.GameLog && (v.LeftAt == null || (v.JoinedAt >= from && v.JoinedAt <= to)))
                    .LoadAsync(ct);
                lookups._visitsOf = ids;
            }
            if (names.Count > 0)
            {
                var list = names.ToList();
                var rows = await db.Users.AsNoTracking().Where(u => list.Contains(u.DisplayName))
                    .Select(u => new { u.Id, u.DisplayName, u.UpdatedAt }).ToListAsync(ct);
                lookups._byName = names.ToDictionary(n => n, n => rows.Where(r => r.DisplayName == n).MaxBy(r => r.UpdatedAt)?.Id, StringComparer.Ordinal);
            }
            if (from <= to) await lookups.LoadStoredAsync(db, entries, from, to, ct);
            return lookups;
        }

        /// <summary>
        /// The events, avatar changes, portals and stickers stored within the batch's time span, for the
        /// resend check of the lines of those kinds: one read per table, not one per line.
        /// </summary>
        private async Task LoadStoredAsync(VrcxContext db, IReadOnlyList<LogEntry> entries, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            var kinds = entries.Select(e => e.EntryCase).ToHashSet();
            void Count(RowKey key) => _stored[key] = _stored.GetValueOrDefault(key) + 1;
            if (kinds.Contains(LogEntry.EntryOneofCase.Event) || kinds.Contains(LogEntry.EntryOneofCase.AvatarChange))
            {
                var events = await db.GameLogEvents.AsNoTracking()
                    .Where(e => e.At >= from && e.At <= to && (e.Kind == "Event" || e.Kind == "AvatarChange"))
                    .Select(e => new { e.At, e.InstanceLocation, e.Kind, e.Data, e.DisplayName })
                    .ToListAsync(ct);
                foreach (var e in events)
                    Count(e.Kind == "Event" ? new RowKey("event", e.At, e.InstanceLocation, e.Data) : new RowKey("avatar", e.At, e.InstanceLocation, e.DisplayName, e.Data));
                _storedTables.UnionWith(["event", "avatar"]);
            }
            if (kinds.Contains(LogEntry.EntryOneofCase.PortalSpawn))
            {
                foreach (var p in await db.PortalSpawns.AsNoTracking().Where(p => p.At >= from && p.At <= to).Select(p => new { p.At, p.InstanceLocation }).ToListAsync(ct))
                    Count(new RowKey("portal", p.At, p.InstanceLocation));
                _storedTables.Add("portal");
            }
            if (kinds.Contains(LogEntry.EntryOneofCase.StickerSpawn))
            {
                foreach (var s in await db.StickerSpawns.AsNoTracking().Where(s => s.At >= from && s.At <= to).Select(s => new { s.At, s.InstanceLocation, s.UserId, s.InventoryId }).ToListAsync(ct))
                    Count(new RowKey("sticker", s.At, s.InstanceLocation, s.UserId, s.InventoryId));
                _storedTables.Add("sticker");
            }
        }

        /// <summary>The players open in an instance by name, read once per instance per batch.</summary>
        public async Task<string?> InInstanceAsync(VrcxContext db, string location, string displayName, CancellationToken ct)
        {
            if (!_namesInInstance.TryGetValue(location, out var here))
            {
                here = [with(StringComparer.Ordinal)];
                foreach (var (userId, name) in await PlayersInAsync(db, location, ct)) here.TryAdd(name, userId);
                _namesInInstance[location] = here;
            }
            return here.GetValueOrDefault(displayName);
        }
    }

    private async Task<GameLogBatchResult> ApplyAsync(GameLogSession session, IReadOnlyList<LogEntry> entries, Repeats repeats, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // The original's addGameLogEntry returns before it stores anything when the game log is
        // turned off. The lines are still acknowledged and the resume point moves on, or the agent
        // would send them again; rows stored earlier stay, and turning it back on does not replay these.
        // That is each account's own choice: one client's log is skipped, the other's is not.
        var settingsOf = await SettingsOfAsync(db, session, entries, ct);
        bool Disabled(GameLogStream? log) => (log?.AccountId ?? (session.Running.Any() ? null : session.AccountId)) is { } id && settingsOf.GetValueOrDefault(id)?.GameLogDisabled == true;
        void MarkLogsOff()
        {
            foreach (var log in session.Logs) log.LogOff = Disabled(log);
        }
        // A sign-in line is read even so: the client may go on in an account whose log is on.
        if (settingsOf.Values.Any(s => s.GameLogDisabled)
            && entries.All(e => e.EntryCase != LogEntry.EntryOneofCase.UserAuthenticated && Disabled(session.Find(e.FileName))))
        {
            var skipped = session.LastEntryAt;
            foreach (var entry in entries)
            {
                if (ResumeTime(entry) is { } resume && (skipped is null || resume > skipped)) skipped = resume;
                // Its stay is left as it is, but the client must not count as running beside the next one.
                if (entry.EntryCase is LogEntry.EntryOneofCase.VrcQuit or LogEntry.EntryOneofCase.LogClosed && session.Find(entry.FileName) is { } gone) gone.Ended = true;
            }
            session.Settle();
            MarkLogsOff();
            var row = await ClientRowAsync(db, session, ct);
            // The client that quit may have been the PC's, which is then the other one's.
            row.AccountId = session.AccountId;
            row.OpenLogs = session.OpenLogs();
            row.LastEntryAt = skipped;
            await db.SaveChangesAsync(ct);
            session.LastEntryAt = skipped;
            desktops.SetPlaying(session.ClientId, session.Connection, session.Playing());
            return new GameLogBatchResult(entries.Count, []);
        }
        var lookups = await BatchLookups.LoadAsync(db, session, entries, ct);
        var published = new List<ServerEvent>();
        var actions = new List<ClientAction>();
        // Built after the save, so the metadata sees the world name and the players this batch added.
        var pendingScreenshots = new List<(GameLogStream Log, string Path, AccountSettings Settings)>();
        var accepted = 0;
        bool? gameNoVr = null;
        var modeChanged = false;
        AccountSettings? onlySettings = null;
        async Task<AccountSettings> SettingsAsync(GameLogStream? log)
        {
            // The account playing in this client, or the only account when the log has not said yet.
            if (log?.AccountId is { } id) return settingsOf.GetValueOrDefault(id) ?? new AccountSettings();
            return onlySettings ??= (await db.Accounts.AsNoTracking().Select(a => a.Settings).Take(2).ToListAsync(ct) is [var only] ? only : null) ?? new AccountSettings();
        }
        DateTimeOffset? newest = session.LastEntryAt;
        // Rows other than stays this batch adds, for one live event per log once they are saved.
        var storedKinds = new Dictionary<GameLogStream, HashSet<string>>();
        void Stored(GameLogStream log, string kind)
        {
            if (!storedKinds.TryGetValue(log, out var kinds)) storedKinds[log] = kinds = [with(StringComparer.Ordinal)];
            kinds.Add(kind);
        }

        // The resend check of a row without a natural key (see Repeats): the n-th identical row of the
        // batch is new while fewer than n are stored. The count comes from the rows read up front, or
        // from the database for a time those cannot answer.
        async Task<bool> NewRowAsync(GameLogStream log, RowKey key, Func<Task<int>> countStored)
        {
            var (n, before) = repeats.Next(log, key);
            if (before >= n || (lookups.StoredCount(key) ?? await countStored()) >= n) return false;
            Stored(log, key.Table);
            return true;
        }

        var currentAt = time.GetUtcNow();
        var lastSpecPlays = new Dictionary<GameLogStream, VideoPlay>();
        // The original's addGameLogVideo / setNowPlaying: a YouTube video is named by the YouTube API when
        // the account has a key; a world's own line already carries the name.
        // The clock the PC's progress pie follows, when this batch changed it.
        NowPlayingPie? pie = null;
        NowPlayingPie Pie(string name, double position, DateTimeOffset loggedAt, double length) =>
            new() { Active = true, Name = name, Position = position, LoggedAt = loggedAt.ToUnixTimeMilliseconds() / 1000.0, Length = length, Speed = 1 };

        // The overlay is the PC's, so only its primary client sets the pie.
        void SetPie(GameLogStream log, NowPlayingPie next)
        {
            if (log == session.Primary) pie = next;
        }

        async Task AddVideoAsync(GameLogStream log, MediaPlay play, bool lookUpYouTube)
        {
            var (videoId, videoName, videoLength) = (play.VideoId == "YouTube" ? null : play.VideoId, play.VideoName, play.VideoLength);
            if (lookUpYouTube && MediaParsers.YouTubeId(play.VideoUrl) is { } youTubeId)
            {
                var s = await SettingsAsync(log);
                if (s.YoutubeApi && !string.IsNullOrEmpty(s.YoutubeApiKey) && await youTube.LookupAsync(youTubeId, s.YoutubeApiKey, ct) is { } video)
                    (videoId, videoName, videoLength) = ("YouTube", video.Title, video.Length ?? videoLength);
            }
            var player = await ResolvePlayerAsync(db, log, lookups, play.DisplayName ?? "", ct);
            Stored(log, "video");
            db.VideoPlays.Add(lastSpecPlays[log] = new VideoPlay
            {
                At = currentAt,
                InstanceLocation = log.CurrentInstanceLocation,
                UserId = player,
                DisplayName = play.DisplayName,
                VideoUrl = play.VideoUrl,
                VideoId = videoId,
                VideoName = videoName,
                VideoPos = play.VideoPos,
                VideoLength = videoLength,
            });
            SetPie(log, Pie(videoName ?? play.VideoUrl, play.VideoPos ?? 0, currentAt, videoLength ?? 0));
        }

        foreach (var entry in entries)
        {
            var at = entry.CreatedAt?.ToDateTimeOffset() ?? time.GetUtcNow();
            currentAt = at;
            if (ResumeTime(entry) is { } resume && (newest is null || resume > newest)) newest = resume;
            if (entry.EntryCase == LogEntry.EntryOneofCase.LogClosed)
            {
                // The client crashed or was ended: its own stays end, those of another client do not.
                if (session.Find(entry.FileName) is { Ended: false } closed)
                {
                    // Another client plays on, so no game stop follows that would clear the pie, and a crash of
                    // that one later must not start the game in this one's instance.
                    var playsOn = session.Running.Any(l => l != closed);
                    session.CrashedIn = playsOn ? null : closed.CurrentInstanceLocation;
                    if (playsOn) SetPie(closed, new NowPlayingPie());
                    await LeaveAllAsync(db, session, closed, at, published, ct);
                    ResetNowPlaying(session, closed, published);
                    closed.Ended = true;
                    session.Settle();
                    modeChanged = true;
                }
                accepted++;
                continue;
            }
            var log = session.LogOf(entry.FileName);
            // Who plays is still taken from a log that is turned off, and that its client is gone.
            if (Disabled(log) && entry.EntryCase != LogEntry.EntryOneofCase.UserAuthenticated)
            {
                if (entry.EntryCase == LogEntry.EntryOneofCase.VrcQuit)
                {
                    (log.Ended, modeChanged) = (true, true);
                    session.Settle();
                }
                accepted++;
                continue;
            }
            switch (entry.EntryCase)
            {
                case LogEntry.EntryOneofCase.UserAuthenticated:
                    if (!string.IsNullOrEmpty(entry.UserAuthenticated.UserId) && !UserIdShape().IsMatch(entry.UserAuthenticated.UserId))
                    {
                        // Whatever the log says here scopes every later row: only a user id may become the PC's account.
                        GameLogMetrics.AccountRejected.Add(1);
                        logger.LogWarning("Ignored a User Authenticated line from {Client} that does not name a VRChat user id", session.ClientId);
                    }
                    else if (!string.IsNullOrEmpty(entry.UserAuthenticated.UserId))
                    {
                        await store.EnsureUserAsync(db, entry.UserAuthenticated.UserId, entry.UserAuthenticated.DisplayName, at, ct);
                        log.AccountId = entry.UserAuthenticated.UserId;
                        log.Ended = false;
                        session.Settle();
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.Location:
                    log.Ended = false;
                    session.CrashedIn = null;
                    await EnterAsync(db, session, log, lookups, entry.Location.Location, entry.Location.WorldName, at, published, ct);
                    ResetNowPlaying(session, log, published);
                    SetPie(log, new NowPlayingPie());
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.LocationDestination:
                    // The original's location-destination: the game is leaving for another instance, so
                    // every stay here ends now (not when the next instance loads) and the client is traveling.
                    SetPie(log, new NowPlayingPie());
                    await LeaveAllAsync(db, session, log, at, published, ct);
                    log.AvatarsByName.Clear();
                    log.LastVideoUrl = null;
                    ResetNowPlaying(session, log, published);
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.PlayerJoined:
                    // The Location line is where the client is going; its own join says that it is there.
                    if (log.AccountId is { } own && entry.PlayerJoined.UserId == own && log.CurrentInstanceLocation is not null
                        && settingsOf.GetValueOrDefault(own)?.SafeAvatarId is { Length: > 0 })
                        log.OwnJoinAt = at;
                    await PlayerAsync(db, session, log, lookups, entry.PlayerJoined, joined: true, at, published, ct);
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.PlayerLeft:
                    await PlayerAsync(db, session, log, lookups, entry.PlayerLeft, joined: false, at, published, ct);
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.VrcQuit:
                    session.CrashedIn = null;
                    // Another client plays on, so no game stop follows that would clear these.
                    if (session.Running.Any(l => l != log))
                    {
                        SetPie(log, new NowPlayingPie());
                        ResetNowPlaying(session, log, published);
                    }
                    await LeaveAllAsync(db, session, log, at, published, ct);
                    log.Ended = true;
                    session.Settle();
                    modeChanged = true;
                    // The original's quit fix: VRChat tends to hang after logging its quit, so the
                    // desktop app kills it - but only for a fresh line, never while replaying old log,
                    // and not while another client runs: the one process left may be that one.
                    if ((await SettingsAsync(log)).VrcQuitFix && !session.Running.Any() && IsFresh(at, TimeSpan.FromSeconds(3)))
                        actions.Add(new ClientAction { QuitVrchat = new QuitVrchat() });
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.Screenshot:
                    {
                        var s = await SettingsAsync(log);
                        var path = entry.Screenshot.Text;
                        if (!string.IsNullOrEmpty(path) && (s.ScreenshotHelper || s.ScreenshotHelperCopyToClipboard) && IsFresh(at))
                            pendingScreenshots.Add((log, path, s));
                        accepted++;
                        break;
                    }

                case LogEntry.EntryOneofCase.Event:
                    if (!string.IsNullOrEmpty(entry.Event.Text))
                    {
                        var (instance, text) = (log.CurrentInstanceLocation, entry.Event.Text);
                        if (await NewRowAsync(log, new RowKey("event", at, instance, text),
                                () => db.GameLogEvents.CountAsync(e => e.At == at && e.InstanceLocation == instance && e.Kind == "Event" && e.Data == text, ct)))
                            db.GameLogEvents.Add(new GameLogEvent { At = at, InstanceLocation = instance, Kind = "Event", Data = text });
                        if (text.StartsWith("VideoError: ", StringComparison.Ordinal) && text.Contains("Sign in to confirm", StringComparison.Ordinal) && IsFresh(at))
                            published.Add(LiveEvents.YouTubeBotError(log.AccountId, text));
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.VideoPlay:
                    {
                        var url = DecodeUri(entry.VideoPlay.VideoUrl);
                        // The original's video-play: the same URL again is not a new play, and worlds with
                        // their own integration name the video in their own "[VRCX]" line instead, and a
                        // world with ProTV nowplaying producers says what plays through those.
                        if (!log.NowPlaying.HasProducer && !string.IsNullOrEmpty(url) && url != log.LastVideoUrl)
                        {
                            log.LastVideoUrl = url;
                            if (!MediaParsers.IsRpcWorld(log.CurrentInstanceLocation) && session.TellsOfWorld(log))
                                await AddVideoAsync(log, new MediaPlay(url, null, null, Blank(entry.VideoPlay.DisplayName), VideoPos: 8), lookUpYouTube: true);
                        }
                        accepted++;
                        break;
                    }

                case LogEntry.EntryOneofCase.NowPlaying:
                    foreach (var effect in log.NowPlaying.Apply(entry.NowPlaying.Text, at))
                    {
                        // Rows once for both clients of an instance; the clock for each account.
                        if (effect is NowPlayingAddVideo or NowPlayingSet or NowPlayingRename ? !session.TellsOfWorld(log) : !SpeaksForAccount(session, log)) continue;
                        switch (effect)
                        {
                            case NowPlayingAddVideo add:
                                await AddVideoAsync(log, new MediaPlay(add.VideoUrl, add.MediaId, null, add.OwnerName, VideoPos: 0), lookUpYouTube: true);
                                break;
                            case NowPlayingSet set:
                                await AddVideoAsync(log, new MediaPlay(set.UrlHidden ? "" : set.VideoUrl, set.VideoId, Blank(set.VideoName), set.OwnerName, VideoPos: 0, VideoLength: set.VideoLength), lookUpYouTube: false);
                                break;
                            case NowPlayingRename rename:
                                // The row this producer's media made, stored now or in an earlier batch.
                                if (lastSpecPlays.GetValueOrDefault(log) is { VideoName: null } row) row.VideoName = rename.VideoName;
                                else if (log.CurrentInstanceLocation is { } here)
                                {
                                    var stored = await db.VideoPlays.Where(v => v.InstanceLocation == here).OrderByDescending(v => v.At).FirstOrDefaultAsync(ct);
                                    if (stored is { VideoName: null }) stored.VideoName = rename.VideoName;
                                }
                                Stored(log, "video");
                                break;
                            case NowPlayingTiming t:
                                published.Add(LiveEvents.NowPlayingSpec(log.AccountId, t));
                                SetPie(log, new NowPlayingPie { Active = true, Name = t.Name, Position = t.Position, LoggedAt = t.At, Length = t.Length, Speed = t.Speed, Paused = t.Paused });
                                break;
                            case NowPlayingClear:
                                published.Add(LiveEvents.NowPlayingSpecCleared(log.AccountId));
                                SetPie(log, new NowPlayingPie());
                                break;
                        }
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.Vrcx:
                    // A dance or cinema world saying what it plays (VRDancing, LSMedia, PopcornPalace).
                    if (MediaParsers.ParseVrcxLine(entry.Vrcx.Text) is { } play)
                    {
                        if (play.VideoUrl != log.LastVideoUrl)
                        {
                            log.LastVideoUrl = play.VideoUrl;
                            if (session.TellsOfWorld(log)) await AddVideoAsync(log, play, lookUpYouTube: play.VideoId == "YouTube");
                        }
                        else if (play.VideoPos is { } pos && SpeaksForAccount(session, log))
                            // The same video again: only its position moved (the original's setNowPlaying update).
                        {
                            published.Add(LiveEvents.NowPlayingPosition(log.AccountId, play.VideoUrl, pos, play.VideoLength ?? 0, at));
                            SetPie(log, Pie(play.VideoName ?? play.VideoUrl, pos, at, play.VideoLength ?? 0));
                        }
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.AvatarChange:
                    {
                        var (name, avatar) = (entry.AvatarChange.DisplayName, entry.AvatarChange.AvatarName);
                        if (log.CurrentInstanceLocation is { } instance && !(session.PhotonLogger && log == session.Primary) && !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(avatar))
                        {
                            var known = log.AvatarsByName.TryGetValue(name, out var previous);
                            log.AvatarsByName[name] = avatar;
                            if (known && previous != avatar && session.TellsOfWorld(log))
                            {
                                var userId = await ResolvePlayerAsync(db, log, lookups, name, ct);
                                if (await NewRowAsync(log, new RowKey("avatar", at, instance, name, avatar),
                                        () => db.GameLogEvents.CountAsync(e => e.At == at && e.InstanceLocation == instance && e.Kind == "AvatarChange" && e.DisplayName == name && e.Data == avatar, ct)))
                                    db.GameLogEvents.Add(new GameLogEvent { At = at, InstanceLocation = instance, Kind = "AvatarChange", Data = avatar, UserId = userId, DisplayName = name });
                            }
                        }
                        accepted++;
                        break;
                    }

                case LogEntry.EntryOneofCase.PortalSpawn:
                    {
                        var instance = log.CurrentInstanceLocation;
                        // The Photon stream names the portal's owner and target, so it stores the spawn.
                        if (!(session.PhotonLogger && session.GameRunning == true && log == session.Primary) && session.TellsOfWorld(log)
                            && await NewRowAsync(log, new RowKey("portal", at, instance), () => db.PortalSpawns.CountAsync(p => p.At == at && p.InstanceLocation == instance, ct)))
                            db.PortalSpawns.Add(new PortalSpawn { At = at, InstanceLocation = instance });
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.StickerSpawn:
                    if (!string.IsNullOrEmpty(entry.StickerSpawn.InventoryId))
                    {
                        var userId = Blank(entry.StickerSpawn.UserId);
                        if (userId is not null) await store.EnsureUserAsync(db, userId, entry.StickerSpawn.DisplayName, at, ct);
                        var (instance, inventoryId) = (log.CurrentInstanceLocation, entry.StickerSpawn.InventoryId);
                        if (session.TellsOfWorld(log) && await NewRowAsync(log, new RowKey("sticker", at, instance, userId, inventoryId),
                                () => db.StickerSpawns.CountAsync(s => s.At == at && s.InstanceLocation == instance && s.UserId == userId && s.InventoryId == inventoryId, ct)))
                            db.StickerSpawns.Add(new StickerSpawn { At = at, InstanceLocation = instance, UserId = userId, DisplayName = Blank(entry.StickerSpawn.DisplayName), InventoryId = inventoryId });
                    }
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.ResourceLoadString:
                case LogEntry.EntryOneofCase.ResourceLoadImage:
                    {
                        var isImage = entry.EntryCase == LogEntry.EntryOneofCase.ResourceLoadImage;
                        var url = isImage ? entry.ResourceLoadImage.Text : entry.ResourceLoadString.Text;
                        if (!string.IsNullOrEmpty(url) && url != log.LastResourceLoadUrl && session.TellsOfWorld(log) && (await SettingsAsync(log)).LogResourceLoad)
                        {
                            db.ResourceLoads.Add(new ResourceLoad { At = at, InstanceLocation = log.CurrentInstanceLocation, Url = url, Kind = isImage ? "image" : "string" });
                            Stored(log, "resource");
                            log.LastResourceLoadUrl = url;
                        }
                        accepted++;
                        break;
                    }

                case LogEntry.EntryOneofCase.UdonException:
                    // The original's udonExceptionLogging: the exception goes to the log, only when asked for.
                    if (IsFresh(at) && (await SettingsAsync(log)).UdonExceptionLogging)
                        logger.LogInformation("UdonException from {Client}: {Text}", session.ClientId, entry.UdonException.Text);
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.OpenvrInit:
                case LogEntry.EntryOneofCase.DesktopMode:
                    // The original's isGameNoVR: which way VRChat started, for the Desktop Mode notification condition.
                    gameNoVr = log.NoVr = entry.EntryCase == LogEntry.EntryOneofCase.DesktopMode;
                    modeChanged = true;
                    accepted++;
                    break;

                case LogEntry.EntryOneofCase.None:
                    // A kind a newer agent knows: dropped, but counted, and said once per connection.
                    GameLogMetrics.UnknownEntries.Add(1);
                    if (!session.WarnedUnknownEntry)
                    {
                        session.WarnedUnknownEntry = true;
                        logger.LogWarning("{Client} sent a game-log line of a kind this server does not know; the agent is newer than the server and such lines are dropped", session.ClientId);
                    }
                    break;

                default:
                    // Known line, nothing to store for it yet.
                    accepted++;
                    break;
            }
        }

        session.Settle();
        // With two clients the PC is in desktop mode only when both are; one that has not said leaves it as it was.
        var modes = session.Running.Select(l => l.NoVr).ToList();
        if (modes.Count > 0) gameNoVr = !modeChanged ? null : modes.Contains(false) ? false : modes.Contains(null) ? null : true;

        var client = await ClientRowAsync(db, session, ct);
        client.AccountId = session.AccountId;
        client.OpenLogs = session.OpenLogs();
        client.LastEntryAt = newest;
        var noVrChanged = gameNoVr is { } noVr && noVr != client.GameNoVr;
        if (gameNoVr is { } mode) client.GameNoVr = mode;

        // A duplicate row throws to HandleBatchAsync, which stores the batch line by line instead.
        await db.SaveChangesAsync(ct);

        session.LastEntryAt = newest;
        await clientState.SetAsync(session.ClientId, new GameClientLive(session.CurrentInstanceLocation, time.GetUtcNow()), ct);
        MarkLogsOff();
        desktops.SetPlaying(session.ClientId, session.Connection, session.Playing());
        foreach (var e in published) bus.Publish(e);
        foreach (var (log, kinds) in storedKinds)
        {
            // A row of an instance is in the game log of every account that is there.
            var others = session.Running.Where(l => l.AccountId != log.AccountId && l.AccountId is not null && log.CurrentInstanceLocation is not null && l.CurrentInstanceLocation == log.CurrentInstanceLocation);
            foreach (var account in others.Select(l => l.AccountId).Prepend(log.AccountId).Distinct())
                bus.Publish(LiveEvents.GameLog(account, log.CurrentInstanceLocation, kinds));
        }
        if (noVrChanged && desktops.Get(session.ClientId) is { } desktop)
            desktops.PublishStatus(session.ClientId, desktop.GameRunning, client.GameNoVr);
        foreach (var (log, path, s) in pendingScreenshots) actions.Add(await ScreenshotActionAsync(db, log, path, s, ct));
        if (pie is not null && desktops.Get(session.ClientId) is { } pc && pc.Can(Capability.Openvr))
        {
            var s = session.AccountId is { } owner && settingsOf.GetValueOrDefault(owner) is { } own ? own : await SettingsAsync(null);
            if (!s.OpenVr) pie = new NowPlayingPie();
            // The original's updateVRLastLocation: progressPie, and with its filter only in rpcWorlds.
            pie.Pie = pie.Active && s.ProgressPie && (!s.ProgressPieFilter || MediaParsers.IsRpcWorld(session.CurrentInstanceLocation));
            if (pie.Active || session.PieShown) actions.Add(new ClientAction { UpdateNowPlayingPie = pie });
            session.PieShown = pie.Active;
        }
        return new GameLogBatchResult(accepted, actions);
    }

    /// <summary>
    /// Keeps the PC's game session times: a start when VRChat is seen running, and the finished session
    /// when it stops (at <paramref name="at"/>, or the last log line when it stopped unseen).
    /// <paramref name="noVr"/>: the running VRChat's process was started with --no-vr, which marks the
    /// PC's game as desktop mode as the log's desktop-mode entry does (the original's AppendDesktopMode).
    /// </summary>
    public async Task GameStateAsync(GameLogSession session, bool running, DateTimeOffset at, CancellationToken ct, bool noVr = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.GameLogClients.FindAsync([session.ClientId], ct);
        if (row is null) return;
        if (running)
        {
            // A reconnect while it keeps running keeps the start it had.
            row.GameStartedAt ??= at;
            // The original's OnProcessStateChanged appends a desktop-mode entry when the running game has
            // --no-vr, for when it started after the log's "VR Disabled" line. Only ever sets it: a game
            // without the argument may still be in desktop mode by its log, and openvr-init clears it.
            if (noVr) row.GameNoVr = true;
        }
        else if (row.GameStartedAt is { } started)
        {
            // The original's game-stop flow clears now playing and the nowplaying producers.
            var published = new List<ServerEvent>();
            foreach (var log in session.Logs) ResetNowPlaying(session, log, published);
            foreach (var e in published) bus.Publish(e);
            var stopped = at;
            // Stopped while the app was away: it ended no later than its last log line.
            if (session.GameRunning != true && session.LastEntryAt is { } last && last > started && last < at) stopped = last;
            row.LastGameStartedAt = started;
            row.LastGameStoppedAt = stopped;
            row.GameStartedAt = null;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// VRChat is not running: the stays of every client on the PC and everyone they had seen there end at
    /// <paramref name="at"/>, as the original's runLastLocationResetFlow does when the game stops. Nothing happens when no stay is open.
    /// </summary>
    public async Task GameStoppedAsync(GameLogSession session, DateTimeOffset at, CancellationToken ct)
    {
        // Not only the running ones: the quit of a game log that is turned off ended no stay.
        var logs = session.Logs.Where(l => !l.Ended || l.CurrentInstanceLocation is not null).ToList();
        if (logs.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var published = new List<ServerEvent>();
        session.Settle();
        foreach (var log in logs)
        {
            await LeaveAllAsync(db, session, log, at, published, ct);
            log.Ended = true;
        }
        if (await db.GameLogClients.FindAsync([session.ClientId], ct) is { } row) row.OpenLogs = [];
        await db.SaveChangesAsync(ct);
        desktops.SetPlaying(session.ClientId, session.Connection, []);
        TellSafeAvatars(session);
        await clientState.SetAsync(session.ClientId, new GameClientLive(null, time.GetUtcNow()), ct);
        foreach (var e in published) bus.Publish(e);
    }

    /// <summary>
    /// The original's processScreenshot: a JSON block naming the author, the world and
    /// instance, and everyone in it, for the desktop app to write into the PNG.
    /// </summary>
    private async Task<ClientAction> ScreenshotActionAsync(VrcxContext db, GameLogStream log, string path, AccountSettings settings, CancellationToken ct)
    {
        var location = VrchatLocation.Parse(log.CurrentInstanceLocation);
        var author = log.AccountId is { } id ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Id, u.DisplayName }).FirstOrDefaultAsync(ct) : null;
        var worldName = location.IsRealInstance
            ? await db.Worlds.AsNoTracking().Where(w => w.Id == location.WorldId).Select(w => w.Name).FirstOrDefaultAsync(ct)
            : null;
        var players = log.CurrentInstanceLocation is { } here
            ? (await PlayersInAsync(db, here, ct)).Select(p => new { id = p.UserId, displayName = p.DisplayName }).ToList()
            : [];
        var metadata = new
        {
            application = "VRCX",
            version = 1,
            author = new { id = author?.Id ?? log.AccountId ?? "", displayName = author?.DisplayName ?? "" },
            world = new { name = worldName ?? "", id = location.WorldId, instanceId = log.CurrentInstanceLocation ?? "" },
            players,
        };
        return new ClientAction
        {
            ProcessScreenshot = new ProcessScreenshot
            {
                Path = path,
                MetadataJson = settings.ScreenshotHelper ? System.Text.Json.JsonSerializer.Serialize(metadata) : "",
                AppendWorldId = settings.ScreenshotHelper && settings.ScreenshotHelperModifyFilename,
                WorldId = location.WorldId,
                CopyToClipboard = settings.ScreenshotHelperCopyToClipboard,
            },
        };
    }

    /// <summary>The players whose game-log stay in an instance is open, with their names.</summary>
    private static async Task<List<(string UserId, string DisplayName)>> PlayersInAsync(VrcxContext db, string location, CancellationToken ct) =>
        (await db.InstanceVisits.AsNoTracking().OpenGameLogStays()
            .Where(v => v.InstanceLocation == location)
            .Select(v => new { v.UserId, v.User.DisplayName })
            .ToListAsync(ct))
        .Select(v => (v.UserId, v.DisplayName)).ToList();

    /// <summary>
    /// The other VRChat clients whose logs say who is where: those on this PC, and those on other
    /// connected PCs. A stay in an instance one of them is in is that log's to end, not this one's.
    /// </summary>
    private IEnumerable<PlayedInstance> Others(GameLogSession session, GameLogStream log) =>
        session.Running.Where(l => l != log).Select(l => new PlayedInstance(l.AccountId, l.CurrentInstanceLocation, l.Present))
            .Concat(desktops.PlayedElsewhere(session.ClientId))
            .Where(o => o.Location is not null);

    /// <summary>The settings of every account the batch is about, in one read.</summary>
    private static async Task<Dictionary<string, AccountSettings>> SettingsOfAsync(VrcxContext db, GameLogSession session, IReadOnlyList<LogEntry> entries, CancellationToken ct)
    {
        var ids = session.Running.Select(l => l.AccountId).Append(session.AccountId).OfType<string>()
            .Concat(entries.Where(e => e.EntryCase == LogEntry.EntryOneofCase.UserAuthenticated).Select(e => e.UserAuthenticated.UserId))
            .Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return [];
        return await db.Accounts.AsNoTracking().Where(a => ids.Contains(a.UserId))
            .Select(a => new { a.UserId, a.Settings }).ToDictionaryAsync(a => a.UserId, a => a.Settings, StringComparer.Ordinal, ct);
    }

    private async Task EnterAsync(VrcxContext db, GameLogSession session, GameLogStream log, BatchLookups lookups, string tag, string? worldName, DateTimeOffset at, List<ServerEvent> published, CancellationToken ct)
    {
        var location = VrchatLocation.Parse(tag);
        if (!location.IsRealInstance) return;

        var instance = await store.EnsureInstanceAsync(db, location, at, ct);
        if (!string.IsNullOrEmpty(worldName)) await store.EnsureWorldAsync(db, location.WorldId, worldName, at, ct);
        // A pipeline user-location can open the account's stay while the PC is reconnecting.
        // The batch preloads open stays. Reuse that row when the actual Joining line arrives,
        // even if Redis already restored the instance. Never move it forward on replay.
        var existing = log.AccountId is null ? null : db.InstanceVisits.Local.FirstOrDefault(v =>
            v.UserId == log.AccountId && v.Source == VisitSource.GameLog && v.LeftAt == null && v.InstanceLocation == instance.Location);
        if (existing is not null && existing.JoinedAt > at && existing.JoinedAt - at <= TimeSpan.FromSeconds(30)
            && !await AlreadyStoredAsync(db, lookups, existing.UserId, instance.Location, at, ct))
            existing.JoinedAt = at;
        if (log.CurrentInstanceLocation == instance.Location) return;

        await LeaveAllAsync(db, session, log, at, published, ct);
        log.CurrentInstanceLocation = instance.Location;
        log.EnteredAt = at;
        log.AvatarsByName.Clear();

        if (log.AccountId is null || existing is not null) return;
        var me = await store.EnsureUserAsync(db, log.AccountId, null, at, ct);
        // A visit of the account's own left open elsewhere (logged from VRChat's location while no PC
        // reported the game, or before this PC reconnected) ends here: a client is in one place. One
        // that another client of the account is in goes on.
        var kept = Others(session, log).Where(o => o.AccountId == me.Id).Select(o => o.Location!).Append(instance.Location).ToHashSet(StringComparer.Ordinal);
        var stale = lookups.OpenVisitsLoaded(me.Id)
            ? []
            : await db.InstanceVisits.OpenGameLogStays()
                .Where(v => v.UserId == me.Id && !kept.Contains(v.InstanceLocation))
                .ToListAsync(ct);
        await CloseStaysAsync(db, log, stale, v => v.UserId == me.Id && !kept.Contains(v.InstanceLocation), at, published, ct);
        if (await AlreadyStoredAsync(db, lookups, me.Id, instance.Location, at, ct)) return;
        db.InstanceVisits.Add(new InstanceVisit { UserId = me.Id, InstanceLocation = instance.Location, JoinedAt = at, Source = VisitSource.GameLog });
        published.Add(LiveEvents.Visit(me.Id, me.DisplayName, instance.Location, instance.WorldId, joined: true, VisitSource.GameLog, log.AccountId, at));
    }

    private async Task PlayerAsync(VrcxContext db, GameLogSession session, GameLogStream log, BatchLookups lookups, LogPlayer player, bool joined, DateTimeOffset at, List<ServerEvent> published, CancellationToken ct)
    {
        if (log.CurrentInstanceLocation is not { } here) return;
        var userId = string.IsNullOrEmpty(player.UserId) ? await ResolvePlayerAsync(db, log, lookups, player.DisplayName, ct) : player.UserId;
        if (userId is null) return;
        // The client's own join/leave lines duplicate what EnterAsync already recorded.
        if (userId == log.AccountId) return;

        var user = await store.EnsureUserAsync(db, userId, player.DisplayName, at, ct);
        var open = db.InstanceVisits.Local.Where(v => v.UserId == userId && v.Source == VisitSource.GameLog && v.LeftAt is null).ToList();
        if (open.Count == 0 && !lookups.OpenVisitsLoaded(userId)) open = await db.InstanceVisits.OpenGameLogStays().Where(v => v.UserId == userId).ToListAsync(ct);
        var instance = await db.Instances.FindAsync([here], ct);
        var worldId = instance?.WorldId ?? VrchatLocation.Parse(here).WorldId;
        var others = Others(session, log).ToList();
        var stay = open.Find(v => v.InstanceLocation == here);
        // Where the log had them last, if no other client's log is there to say when they leave.
        var elsewhere = open.Where(v => v != stay && !others.Any(o => o.Location == v.InstanceLocation)).ToList();
        // Another client in this instance whose log has them too. In the same account, it told of them already.
        var alsoSeen = others.Where(o => o.Location == here && (o.Present.Contains(userId) || o.AccountId == userId)).ToList();
        void Tell(string location, bool arrived) =>
            published.Add(LiveEvents.Visit(userId, user.DisplayName, location, worldId, arrived, VisitSource.GameLog, log.AccountId, at));

        if (joined)
        {
            var news = log.Present.Add(userId);
            if (stay is not null)
            {
                // One stay for both logs, but each account hears of it from its own.
                if (news && alsoSeen.Count > 0 && !alsoSeen.Any(o => o.AccountId == log.AccountId)) Tell(here, arrived: true);
                return;
            }
            foreach (var left in elsewhere) left.LeftAt = at;
            if (await AlreadyStoredAsync(db, lookups, userId, here, at, ct)) return;
            db.InstanceVisits.Add(new InstanceVisit { UserId = userId, InstanceLocation = here, JoinedAt = at, Source = VisitSource.GameLog });
            Tell(here, arrived: true);
            return;
        }

        var had = log.Present.Remove(userId);
        log.AvatarsByName.Remove(player.DisplayName);
        // A client that leaves logs everyone it leaves behind as leaving. While another one is still
        // there with them, the stay ends when that log says so.
        if (alsoSeen.Count > 0)
        {
            if (had && !alsoSeen.Any(o => o.AccountId == log.AccountId)) Tell(here, arrived: false);
            return;
        }
        if ((stay ?? elsewhere.FirstOrDefault()) is not { } ending) return;
        ending.LeftAt = at;
        Tell(ending.InstanceLocation, arrived: false);
    }

    /// <summary>
    /// The desktop app resends log it is unsure was received; a join already stored (with the same
    /// time) is the same stay, which must not be stored again. That copy would never be closed.
    /// </summary>
    private static async Task<bool> AlreadyStoredAsync(VrcxContext db, BatchLookups lookups, string userId, string location, DateTimeOffset at, CancellationToken ct) =>
        db.InstanceVisits.Local.Any(v => v.UserId == userId && v.InstanceLocation == location && v.JoinedAt == at && v.Source == VisitSource.GameLog)
        || (!lookups.JoinsLoaded(userId, at) && await db.InstanceVisits.AnyAsync(v => v.UserId == userId && v.InstanceLocation == location && v.JoinedAt == at && v.Source == VisitSource.GameLog, ct));

    /// <summary>
    /// The client left its instance: close its own visit and everyone it had seen there. While another
    /// client is in the same instance everyone else stays, and so does the account if that is its own too.
    /// </summary>
    private async Task LeaveAllAsync(VrcxContext db, GameLogSession session, GameLogStream log, DateTimeOffset at, List<ServerEvent> published, CancellationToken ct)
    {
        if (log.CurrentInstanceLocation is not { } location) return;
        log.CurrentInstanceLocation = null;
        log.OwnJoinAt = null;
        log.Present.Clear();

        var staying = Others(session, log).Where(o => o.Location == location).ToList();
        if (staying.Count > 0 && (log.AccountId is null || staying.Any(o => o.AccountId == log.AccountId))) return;
        var only = staying.Count > 0 ? log.AccountId : null;
        var open = await db.InstanceVisits.Include(v => v.User).OpenGameLogStays()
            .Where(v => v.InstanceLocation == location && (only == null || v.UserId == only))
            .ToListAsync(ct);
        await CloseStaysAsync(db, log, open, v => v.InstanceLocation == location && (only == null || v.UserId == only), at, published, ct);
    }

    /// <summary>
    /// Ends the open game-log stays among <paramref name="stored"/> and those this batch added that
    /// match <paramref name="added"/> (not saved yet, so looked for in the context), and tells
    /// pages each one left.
    /// </summary>
    private static async Task CloseStaysAsync(VrcxContext db, GameLogStream log, List<InstanceVisit> stored, Func<InstanceVisit, bool> added, DateTimeOffset at, List<ServerEvent> published, CancellationToken ct)
    {
        foreach (var visit in stored.Union(db.InstanceVisits.Local.Where(v => v.Source == VisitSource.GameLog && added(v))).ToList())
        {
            if (visit.LeftAt is not null) continue;
            visit.LeftAt = at;
            var name = visit.User?.DisplayName ?? (await db.Users.FindAsync([visit.UserId], ct))?.DisplayName ?? "";
            published.Add(LiveEvents.Visit(visit.UserId, name, visit.InstanceLocation, VrchatLocation.Parse(visit.InstanceLocation).WorldId, joined: false, VisitSource.GameLog, log.AccountId, at));
        }
    }

    /// <summary>Older log lines name players without an id; whoever we have seen in this instance under that name is the best guess.</summary>
    private static async Task<string?> ResolvePlayerAsync(VrcxContext db, GameLogStream log, BatchLookups lookups, string? displayName, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(displayName)) return null;
        if (log.CurrentInstanceLocation is not null)
        {
            // A join earlier in the same batch is not saved yet.
            var pending = db.InstanceVisits.Local
                .Where(v => v.InstanceLocation == log.CurrentInstanceLocation && v.Source == VisitSource.GameLog && v.LeftAt is null)
                .Select(v => v.UserId)
                .FirstOrDefault(id => db.Users.Local.FirstOrDefault(u => u.Id == id)?.DisplayName == displayName);
            if (pending is not null) return pending;
            var inInstance = await lookups.InInstanceAsync(db, log.CurrentInstanceLocation, displayName, ct);
            if (inInstance is not null) return inInstance;
        }
        if (lookups.TryGetByName(displayName, out var known)) return known;
        return await db.Users.Where(u => u.DisplayName == displayName).OrderByDescending(u => u.UpdatedAt).Select(u => u.Id).FirstOrDefaultAsync(ct);
    }
}

/// <summary>Game-log counters on /metrics.</summary>
public static class GameLogMetrics
{
    public const string MeterName = "VRCX.GameLog";
    private static readonly System.Diagnostics.Metrics.Meter Meter = new(MeterName);

    /// <summary>Lines dropped because they could not be stored, so one bad line does not block the rest.</summary>
    public static readonly System.Diagnostics.Metrics.Counter<long> SkippedLines =
        Meter.CreateCounter<long>("vrcx_gamelog_lines_skipped", description: "Game-log lines that could not be stored and were skipped");

    /// <summary>Times a line's time was beyond now plus the tolerance, so the resume point was held back (a PC clock that is wrong).</summary>
    public static readonly System.Diagnostics.Metrics.Counter<long> ResumeClamped =
        Meter.CreateCounter<long>("vrcx_gamelog_resume_clamped", description: "Game-log resume points held back because the line's time is in the future");

    /// <summary>User Authenticated lines whose id is not shaped like a VRChat user id, so the PC's account was left as it was.</summary>
    public static readonly System.Diagnostics.Metrics.Counter<long> AccountRejected =
        Meter.CreateCounter<long>("vrcx_gamelog_account_rejected", description: "User Authenticated lines naming something that is not a VRChat user id");

    /// <summary>Lines of a kind this server does not know (an agent newer than the server); they are dropped.</summary>
    public static readonly System.Diagnostics.Metrics.Counter<long> UnknownEntries =
        Meter.CreateCounter<long>("vrcx_gamelog_entries_unknown", description: "Game-log lines of a kind the server does not know");
}
