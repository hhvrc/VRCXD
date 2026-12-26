namespace VRCX.Common.Features.LegacyImport;

// The game log. The original kept one game log for the PC (not per account); here every row is
// global and an account's log is the rows in the instances it stayed in, so each stay is given
// to the account that played it.
public sealed partial class LegacyImporter
{
    private static readonly TimeSpan PairTolerance = TimeSpan.FromSeconds(5);

    private sealed record Stay(DateTimeOffset At, DateTimeOffset? End, string? Instance, string? WorldName, string? GroupName)
    {
        /// <summary>When the PC left: its own end, else the next stay's start, else its start.</summary>
        public DateTimeOffset Until { get; set; }
        public string? Account { get; set; }
    }

    private sealed record JoinLeave(DateTimeOffset At, bool Joined, string? DisplayName, string? Instance, string? UserId, long? TimeMs);

    /// <summary>
    /// One copy of each instance, user id and name the join/leave lines repeat. Pairing them needs
    /// every line at once, and a large log has hundreds of thousands of lines over a few thousand
    /// instances and players, so sharing the strings is most of what the lines would take.
    /// </summary>
    private sealed class StringPool
    {
        private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);

        public string? Get(string? value)
        {
            if (value is null) return null;
            if (_strings.TryGetValue(value, out var shared)) return shared;
            _strings[value] = value;
            return value;
        }
    }

    private List<Stay> _stays = [];

    /// <summary>The stay the PC was in at <paramref name="at"/>, if any.</summary>
    private Stay? StayAt(DateTimeOffset at)
    {
        var lo = 0;
        var hi = _stays.Count - 1;
        var found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (_stays[mid].At <= at + PairTolerance)
            {
                found = mid;
                lo = mid + 1;
            }
            else hi = mid - 1;
        }
        if (found < 0) return null;
        var stay = _stays[found];
        return at <= stay.Until + PairTolerance ? stay : null;
    }

    private async Task GameLogAsync()
    {
        var locationReport = _report.Table("gamelog_location", "stored_instance_visits (the account's stays, source game_log)");
        var joinReport = _report.Table("gamelog_join_leave", "stored_instance_visits (other players, source game_log) + unidentified_visits");
        var joinLeave = ReadGameLog(locationReport, joinReport);

        AssignStayAccounts(joinLeave);
        await StaysAsync(locationReport);
        await PlayersAsync(joinReport, joinLeave);
        await GameLogRowsAsync();
    }

    /// <summary>The PC's stays (into <c>_stays</c>) and the join and leave lines of the file, which the import and the check both start from.</summary>
    private List<JoinLeave> ReadGameLog(TableReport locationReport, TableReport joinReport)
    {
        // ---- gamelog_location: the PC's own stays ----
        foreach (var r in _src.Rows("gamelog_location", "created_at", "location", "world_id", "world_name", "time", "group_name"))
        {
            locationReport.Read++;
            if (r.Time(0) is not { } at)
            {
                locationReport.Skip("no parseable created_at");
                continue;
            }
            var raw = r.String(1) ?? "";
            var location = VRCX.Vrchat.VrchatLocation.Parse(raw);
            var time = r.Long(4);
            _stays.Add(new Stay(at, time > 0 ? at + TimeSpan.FromMilliseconds(time.Value) : null, location.IsRealInstance ? location.InstanceLocation : null, r.String(3), r.String(5)));
        }
        _stays = _stays.OrderBy(s => s.At).ToList();
        for (var i = 0; i < _stays.Count; i++)
            _stays[i].Until = _stays[i].End ?? (i + 1 < _stays.Count ? _stays[i + 1].At : _stays[i].At);

        // ---- gamelog_join_leave: who came and went ----
        var joinLeave = new List<JoinLeave>();
        var pool = new StringPool();
        foreach (var r in _src.Rows("gamelog_join_leave", "created_at", "type", "display_name", "location", "user_id", "time"))
        {
            joinReport.Read++;
            if (r.Time(0) is not { } at)
            {
                joinReport.Skip("no parseable created_at");
                continue;
            }
            var type = r.String(1);
            if (type is not ("OnPlayerJoined" or "OnPlayerLeft"))
            {
                joinReport.Skip($"unknown type {type}");
                continue;
            }
            var location = VRCX.Vrchat.VrchatLocation.Parse(r.String(3) ?? "");
            var userId = r.String(4) ?? ResolveName(r.String(2));
            joinLeave.Add(new JoinLeave(at, type == "OnPlayerJoined", pool.Get(r.String(2)), location.IsRealInstance ? pool.Get(location.InstanceLocation) : null, pool.Get(userId), r.Long(5)));
        }
        return joinLeave;
    }

    /// <summary>
    /// The original logs the PC's own player joining every instance, so a stay belongs to the
    /// account whose join line falls in it. Stays without one (a crash, or a log line that named
    /// nobody) take the account seen nearest in time, then the fallback account.
    /// </summary>
    private void AssignStayAccounts(List<JoinLeave> joinLeave)
    {
        var accountIds = _accounts.Select(a => a.UserId).ToHashSet(StringComparer.Ordinal);
        var own = joinLeave.Where(j => j.Joined && j.UserId is not null && accountIds.Contains(j.UserId)).OrderBy(j => j.At).ToList();
        int byJoin = 0, byNearest = 0, byFallback = 0;
        foreach (var stay in _stays)
        {
            var inStay = own.FirstOrDefault(j => j.At >= stay.At - PairTolerance && j.At <= stay.Until + PairTolerance && (j.Instance == stay.Instance || j.Instance is null));
            if (inStay is not null)
            {
                stay.Account = inStay.UserId;
                byJoin++;
            }
        }
        var fallback = _options.GameLogAccountId
            ?? (_accounts.Count == 1 ? _accounts[0].UserId : null)
            ?? _stays.Where(s => s.Account is not null).GroupBy(s => s.Account).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
            ?? _accounts.FirstOrDefault()?.UserId;
        var known = _stays.Where(s => s.Account is not null).ToList();
        foreach (var stay in _stays.Where(s => s.Account is null))
        {
            // Nearest stay whose account is known, within a day: the same session at the PC.
            var nearest = known.MinBy(k => Math.Abs((k.At - stay.At).Ticks));
            if (nearest is not null && Math.Abs((nearest.At - stay.At).TotalHours) <= 24)
            {
                stay.Account = nearest.Account;
                byNearest++;
            }
            else
            {
                stay.Account = fallback;
                byFallback++;
            }
        }
        if (_stays.Count > 0)
            _report.Notes.Add($"game log stays: {byJoin} owned by the account whose own join line is in them, {byNearest} by the nearest such stay within a day, {byFallback} by the fallback account");
    }

    private async Task StaysAsync(TableReport report) => await VisitsAsync(report, "stage_stays", StayRows(report), own: true);

    private List<object?[]> StayRows(TableReport report)
    {
        var rows = new List<object?[]>();
        foreach (var stay in _stays)
        {
            if (stay.Instance is null)
            {
                report.Skip("not an instance (local test world, offline or traveling)");
                continue;
            }
            if (stay.Account is null)
            {
                report.Skip("no account to own it");
                continue;
            }
            rows.Add([stay.Account, stay.Instance, stay.At, stay.End ?? stay.At, stay.WorldName, stay.GroupName, null, true]);
        }
        return rows;
    }

    private async Task PlayersAsync(TableReport report, List<JoinLeave> joinLeave)
    {
        var (visits, unidentified) = PlayerRows(report, joinLeave);
        await VisitsAsync(report, "stage_players", visits, own: false);
        await UnidentifiedAsync(unidentified);
    }

    /// <summary>The visits of other players, paired from their join and leave lines: those with a user id, and those named only by display name.</summary>
    private (List<object?[]> Visits, List<object?[]> Unidentified) PlayerRows(TableReport report, List<JoinLeave> joinLeave)
    {
        var accountIds = _accounts.Select(a => a.UserId).ToHashSet(StringComparer.Ordinal);
        var visits = new List<object?[]>();
        var unidentified = new List<object?[]>();

        void Emit(JoinLeave first, DateTimeOffset joined, DateTimeOffset left)
        {
            if (left < joined) left = joined;
            if (first.UserId is not null) visits.Add([first.UserId, first.Instance, joined, left, null, null, first.DisplayName, false]);
            else unidentified.Add([first.DisplayName ?? "", first.Instance, joined, left]);
        }

        var usable = new List<JoinLeave>();
        foreach (var j in joinLeave)
        {
            if (j.Instance is null)
            {
                report.Skip("not an instance (local test world, or no location)");
                continue;
            }
            var stay = StayAt(j.At);
            if (j.UserId is not null && accountIds.Contains(j.UserId) && (stay is null || stay.Account == j.UserId))
            {
                report.Skip("the PC's own join/leave line: the stay itself (this server does not store it twice either)");
                continue;
            }
            if (j.UserId is null && string.IsNullOrEmpty(j.DisplayName))
            {
                report.Skip("neither a user id nor a name");
                continue;
            }
            usable.Add(j);
        }

        foreach (var group in usable.GroupBy(j => (Key: j.UserId ?? "name:" + j.DisplayName, j.Instance)))
        {
            JoinLeave? open = null;
            foreach (var j in group.OrderBy(j => j.At).ThenBy(j => j.Joined ? 1 : 0))
            {
                var openUntil = open is null ? (DateTimeOffset?)null : StayAt(open.At)?.Until;
                if (open is not null && openUntil is { } until && j.At > until + PairTolerance)
                {
                    // The PC left in between without a leave line for them (a crash): it ended with the stay.
                    Emit(open, open.At, until);
                    open = null;
                }
                if (j.Joined)
                {
                    if (open is not null) Emit(open, open.At, j.At);
                    open = j;
                }
                else if (open is not null)
                {
                    Emit(open, open.At, j.At);
                    open = null;
                }
                else
                {
                    // A leave with no join before it: its time is how long they had been there.
                    Emit(j, j.TimeMs > 0 ? j.At - TimeSpan.FromMilliseconds(j.TimeMs.Value) : j.At, j.At);
                }
            }
            if (open is not null) Emit(open, open.At, StayAt(open.At)?.Until ?? open.At);
        }

        return (visits, unidentified);
    }

    private async Task UnidentifiedAsync(List<object?[]> unidentified)
    {
        var unidentifiedReport = _report.Table("gamelog_join_leave (players named only by display name)", "unidentified_visits");
        unidentifiedReport.Read = unidentified.Count;
        if (Skipped(UnidentifiedSpec)) return;
        await BulkAsync(unidentifiedReport, "stage_unidentified", [Text("display_name"), Text("instance_location"), Time("joined_at"), Time("left_at")],
            Rows(unidentified, r => _refs.Instance(r[1] as string, (DateTimeOffset)r[2]!)), async pg =>
            {
                await OverwriteAsync(pg, UnidentifiedSpec.Target, unidentifiedReport, "stage_unidentified");
                unidentifiedReport.Inserted += await pg.ExecuteAsync("""
                    INSERT INTO unidentified_visits (display_name, instance_location, joined_at, left_at)
                    SELECT DISTINCT ON (s.display_name, s.instance_location, s.joined_at) s.display_name, s.instance_location, s.joined_at, s.left_at
                    FROM stage_unidentified s
                    WHERE NOT EXISTS (
                        SELECT 1 FROM unidentified_visits t
                        WHERE t.display_name = s.display_name AND t.instance_location = s.instance_location
                          AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds')
                    """, _ct);
            });
    }

    /// <summary>
    /// Stays and player visits into stored_instance_visits. A visit this server recorded itself
    /// from the same log line (same user, instance and join time) is the same stay: it is kept,
    /// and given the leave time if it never got one.
    /// </summary>
    private async Task VisitsAsync(TableReport report, string stage, IEnumerable<object?[]> rows, bool own)
    {
        if (Skipped(VisitSpec)) return;
        await BulkAsync(report, stage, VisitColumns, Rows(rows, r =>
        {
            var at = (DateTimeOffset)r[2]!;
            _refs.User((string)r[0]!, r[6] as string, at);
            _refs.Instance((string)r[1]!, at, r[4] as string, r[5] as string);
        }), async pg =>
        {
            if (own) await AlignAccountStaysAsync(pg, stage);
            await OverwriteAsync(pg, VisitSpec.Target, report, stage);
            report.Updated += await pg.ExecuteAsync($"""
                UPDATE stored_instance_visits t SET left_at = s.left_at
                FROM {stage} s
                WHERE t.user_id = s.user_id AND t.source = 'game_log' AND t.instance_location = s.instance_location
                  AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds'
                  AND t.left_at IS NULL AND s.left_at IS NOT NULL
                """, _ct);
            report.Inserted += await pg.ExecuteAsync($"""
                INSERT INTO stored_instance_visits (user_id, instance_location, joined_at, left_at, source, display_name, world_name, group_name)
                SELECT DISTINCT ON (s.user_id, s.instance_location, s.joined_at)
                       s.user_id, s.instance_location, s.joined_at, s.left_at, 'game_log'::visit_source, s.display_name, s.world_name, s.group_name
                FROM {stage} s
                WHERE NOT EXISTS (
                    SELECT 1 FROM stored_instance_visits t
                    WHERE t.user_id = s.user_id AND t.source = 'game_log' AND t.instance_location = s.instance_location
                      AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds')
                """, _ct);
        });
        if (own && _pg is not null)
            _report.Notes.Add("an account's stays match within 2 seconds, or by an unambiguous completed stay inside the file's interval (join up to 30 seconds later, leave up to 10 seconds earlier)");
    }

    // A pipeline location can stand in for a missing Joining line. As in
    // GameLogIngestor, allow up to 30 seconds of startup delay, but only for
    // a closed stay whose end independently corroborates the match. Include
    // ordinary matches in both counts so a quick return cannot steal one.
    // Only the temporary copy changes. Keep the server's actual join time.
    private Task<int> AlignAccountStaysAsync(PgTarget pg, string stage) =>
        pg.ExecuteAsync($"""
            WITH candidates AS (
                SELECT s.ctid AS source_row, t.joined_at,
                       t.joined_at > s.joined_at + interval '2 seconds' AS delayed,
                       count(*) OVER (PARTITION BY s.ctid) AS targets,
                       count(*) OVER (PARTITION BY t.id) AS sources
                FROM {stage} s JOIN stored_instance_visits t
                  ON t.user_id = s.user_id AND t.instance_location = s.instance_location
                  AND t.source = 'game_log'
                  AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '30 seconds'
                WHERE s.own_stay AND (t.joined_at <= s.joined_at + interval '2 seconds'
                    OR (t.left_at > t.joined_at AND t.left_at BETWEEN s.left_at - interval '10 seconds' AND s.left_at))
            )
            UPDATE {stage} s SET joined_at = c.joined_at FROM candidates c
            WHERE s.ctid = c.source_row AND c.delayed AND c.targets = 1 AND c.sources = 1
            """, _ct);

    private static readonly StageColumn[] VideoColumns = [Time("at"), Text("location"), Text("video_url"), Text("video_name"), Text("video_id"), Text("display_name"), Text("user_id")];
    private static readonly StageColumn[] PortalColumns = [Time("at"), Text("location"), Text("user_id"), Text("display_name"), Text("target"), Text("target_world_name")];
    private static readonly StageColumn[] ResourceColumns = [Time("at"), Text("location"), Text("url"), Text("kind")];
    private static readonly StageColumn[] EventColumns = [Time("at"), Text("location"), Text("kind"), Text("data"), Text("user_id"), Text("display_name")];

    // The rows of each table as the import writes them, and what it does to a row before it is staged
    // (the instance and user it points at). The check builds the same rows with the same two steps.

    private IEnumerable<object?[]> VideoRows(TableReport video)
    {
        foreach (var r in _src.Rows("gamelog_video_play", "created_at", "video_url", "video_name", "video_id", "location", "display_name", "user_id"))
        {
            video.Read++;
            if (r.Time(0) is not { } at || r.String(1) is not { } url)
            {
                video.Skip("no created_at or video_url");
                continue;
            }
            var name = r.String(5);
            var userId = r.String(6) ?? ResolveName(name);
            yield return [at, r.String(4), url, r.String(2), r.String(3), name, userId];
        }
    }

    private void PrepareVideo(object?[] r)
    {
        var at = (DateTimeOffset)r[0]!;
        r[1] = _refs.Instance(r[1] as string, at);
        if (r[6] is string u) _refs.User(u, r[5] as string, at);
    }

    private IEnumerable<object?[]> PortalRows(TableReport portal)
    {
        foreach (var r in _src.Rows("gamelog_portal_spawn", "created_at", "display_name", "location", "user_id", "instance_id", "world_name"))
        {
            portal.Read++;
            if (r.Time(0) is not { } at)
            {
                portal.Skip("no created_at");
                continue;
            }
            yield return [at, r.String(2), r.String(3) ?? ResolveName(r.String(1)), r.String(1), r.String(4), r.String(5)];
        }
    }

    private void PreparePortal(object?[] r)
    {
        var at = (DateTimeOffset)r[0]!;
        r[1] = _refs.Instance(r[1] as string, at);
        if (r[2] is string u) _refs.User(u, r[3] as string, at);
    }

    private IEnumerable<object?[]> ResourceRows(TableReport resource)
    {
        foreach (var r in _src.Rows("gamelog_resource_load", "created_at", "resource_url", "resource_type", "location"))
        {
            resource.Read++;
            if (r.Time(0) is not { } at || r.String(1) is not { } url)
            {
                resource.Skip("no created_at or resource_url");
                continue;
            }
            var kind = r.String(2) switch
            {
                "ImageLoad" => "image",
                "StringLoad" => "string",
                var other => other?.ToLowerInvariant() ?? "string",
            };
            yield return [at, r.String(3), url, kind];
        }
    }

    private void PrepareResource(object?[] r) => r[1] = _refs.Instance(r[1] as string, (DateTimeOffset)r[0]!);

    private IEnumerable<object?[]> EventRows(TableReport events)
    {
        foreach (var r in _src.Rows("gamelog_event", "created_at", "data"))
        {
            events.Read++;
            if (r.Time(0) is not { } at || r.Raw(1) is not { } data)
            {
                events.Skip("no created_at or data");
                continue;
            }
            // The original stored no location with these; the stay the PC was in says where, as this server records it.
            yield return [at, StayAt(at)?.Instance, "Event", data, null, null];
        }
    }

    private IEnumerable<object?[]> ExternalRows(TableReport external)
    {
        foreach (var r in _src.Rows("gamelog_external", "created_at", "message", "display_name", "user_id", "location"))
        {
            external.Read++;
            if (r.Time(0) is not { } at || r.Raw(1) is not { } message)
            {
                external.Skip("no created_at or message");
                continue;
            }
            yield return [at, r.String(4), "External", message, r.String(3), r.String(2)];
        }
    }

    private void PrepareEvent(object?[] r)
    {
        var at = (DateTimeOffset)r[0]!;
        r[1] = _refs.Instance(r[1] as string, at);
        if (r[4] is string u) _refs.User(u, r[5] as string, at);
    }

    /// <summary>Video plays, portal spawns, Udon resource loads and the free-form event/external lines.</summary>
    private async Task GameLogRowsAsync()
    {
        var video = _report.Table("gamelog_video_play", "video_plays");
        if (!Skipped(VideoSpec)) await BulkAsync(video, "stage_video", VideoColumns, Rows(VideoRows(video), PrepareVideo), async pg =>
        {
            await OverwriteAsync(pg, VideoSpec.Target, video);
            video.Inserted += await pg.ExecuteAsync("""
                INSERT INTO video_plays (at, instance_location, user_id, display_name, video_url, video_name, video_id)
                SELECT DISTINCT ON (s.at, s.video_url) s.at, s.location, s.user_id, s.display_name, s.video_url, s.video_name, s.video_id
                FROM stage_video s
                ON CONFLICT (at, video_url) DO NOTHING
                """, _ct);
        });

        var portal = _report.Table("gamelog_portal_spawn", "portal_spawns");
        if (!Skipped(PortalSpec)) await BulkAsync(portal, "stage_portal", PortalColumns, Rows(PortalRows(portal), PreparePortal), async pg =>
        {
            await OverwriteAsync(pg, PortalSpec.Target, portal);
            portal.Inserted += await pg.ExecuteAsync("""
                INSERT INTO portal_spawns (at, instance_location, user_id, display_name, target_instance_location, target_world_name)
                SELECT DISTINCT ON (s.at, s.display_name) s.at, s.location, s.user_id, s.display_name, s.target, s.target_world_name
                FROM stage_portal s
                WHERE NOT EXISTS (
                    SELECT 1 FROM portal_spawns t
                    WHERE t.at BETWEEN s.at - interval '2 seconds' AND s.at + interval '2 seconds'
                      AND t.instance_location IS NOT DISTINCT FROM s.location
                      AND (t.display_name IS NULL OR t.display_name IS NOT DISTINCT FROM s.display_name))
                """, _ct);
        });

        var resource = _report.Table("gamelog_resource_load", "resource_loads");
        if (!Skipped(ResourceSpec)) await BulkAsync(resource, "stage_resource", ResourceColumns, Rows(ResourceRows(resource), PrepareResource), async pg =>
        {
            await OverwriteAsync(pg, ResourceSpec.Target, resource);
            resource.Inserted += await pg.ExecuteAsync("""
                INSERT INTO resource_loads (at, instance_location, url, kind)
                SELECT DISTINCT ON (s.at, s.url) s.at, s.location, s.url, s.kind FROM stage_resource s
                ON CONFLICT (at, url) DO NOTHING
                """, _ct);
        });

        // gamelog_event and gamelog_external -> game_log_events (Kind Event / External)
        var events = _report.Table("gamelog_event", "game_log_events (kind Event)");
        if (!Skipped(EventSpec)) await GameLogEventsAsync(events, EventRows(events));
        var external = _report.Table("gamelog_external", "game_log_events (kind External)");
        if (!Skipped(EventSpec)) await GameLogEventsAsync(external, ExternalRows(external));
    }

    private Task GameLogEventsAsync(TableReport report, IEnumerable<object?[]> rows) =>
        BulkAsync(report, "stage_events", EventColumns, Rows(rows, PrepareEvent), async pg =>
        {
            await OverwriteAsync(pg, EventSpec.Target, report);
            report.Inserted += await pg.ExecuteAsync("""
                INSERT INTO game_log_events (at, instance_location, kind, data, user_id, display_name)
                SELECT DISTINCT ON (s.at, s.kind, s.data) s.at, s.location, s.kind, s.data, s.user_id, s.display_name
                FROM stage_events s
                WHERE NOT EXISTS (SELECT 1 FROM game_log_events t WHERE t.at = s.at AND t.kind = s.kind AND t.data = s.data)
                """, _ct);
        });
}
