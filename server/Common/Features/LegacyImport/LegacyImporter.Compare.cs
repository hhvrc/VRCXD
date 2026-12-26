using Npgsql;
using NpgsqlTypes;

namespace VRCX.Common.Features.LegacyImport;

// The check: the same feed rows the import would stage, read against what this server holds, with
// nothing written. The staging, the keys and the row mapping are the import's own, so "the same row"
// has one definition.
public sealed partial class LegacyImporter
{
    /// <summary>The compared text of a time (milliseconds since the epoch) back to a timestamp, and of an interval (milliseconds) and of joined lines to an array, for an overwrite.</summary>
    private const string TimeCast = "(timestamptz 'epoch' + u.v::bigint * interval '1 millisecond')";
    private const string IntervalCast = "(u.v::bigint * interval '1 millisecond')";
    private const string LinesCast = "string_to_array(u.v, E'\n')";

    private static readonly CompareColumn[] PresenceCompared =
    [
        new("location"), new("previous_location"), new("duration", 5000, Db: "duration_at_previous", Cast: IntervalCast), new("display_name", FilledFromVrchat: true), new("world_name", FilledFromVrchat: true), new("group_name", FilledFromVrchat: true),
    ];

    /// <summary>How each feed is compared, by the table it lands in. The import's overwrite uses the same specs, so what it changes is what the check showed.</summary>
    private static readonly Lazy<Dictionary<string, CompareSpec>> SpecTable = new(() => new CompareSpec[]
    {
        new CompareSpec("feed_gps + feed_online_offline", "presence_events",
                """
                SELECT user_id, CASE kind WHEN 'location' THEN 'location:' || coalesce(location, '') ELSE kind END, at, NULL::text, NULL::text,
                       nullif(location, ''), nullif(previous_location, ''), (extract(epoch FROM duration) * 1000)::bigint::text, nullif(display_name, ''), nullif(world_name, ''), nullif(group_name, '')
                FROM (SELECT DISTINCT ON (user_id, at, kind) * FROM stage_presence ORDER BY user_id, at, kind) f
                """,
                """
                SELECT user_id, CASE kind::text WHEN 'location' THEN 'location:' || coalesce(location, '') WHEN 'active' THEN 'offline' ELSE kind::text END, at,
                       CASE WHEN kind::text = 'active' THEN 'active' END, id::text,
                       nullif(location, ''), nullif(previous_location, ''), (extract(epoch FROM duration_at_previous) * 1000)::bigint::text, nullif(display_name, ''), nullif(world_name, ''), nullif(group_name, '')
                FROM presence_events WHERE kind::text IN ('location', 'online', 'offline', 'active')
                """,
                PresenceCompared, IgnoreUnpairedServerNote: "active", Stage: "stage_presence", Table: "presence_events"),
        new CompareSpec("feed_status", "user_status_changes",
                """
                SELECT user_id, '', at, NULL::text, NULL::text, status, nullif(status_description, ''), previous_status, nullif(previous_status_description, ''), nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_status ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, id::text, status, nullif(status_description, ''), previous_status, nullif(previous_status_description, ''), nullif(display_name, '') FROM user_status_changes",
                [new("status"), new("status_description"), new("previous_status"), new("previous_status_description"), new("display_name", FilledFromVrchat: true)], Stage: "stage_status", Table: "user_status_changes", ContentWindow: TimeSpan.FromHours(1)),
        new CompareSpec("feed_bio", "user_bio_changes",
                """
                SELECT user_id, '', at, NULL::text, NULL::text, bio, nullif(array_to_string(bio_links, E'\n'), ''), previous_bio, nullif(array_to_string(previous_bio_links, E'\n'), ''), nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_bio ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, id::text, bio, nullif(array_to_string(bio_links, E'\n'), ''), previous_bio, nullif(array_to_string(previous_bio_links, E'\n'), ''), nullif(display_name, '') FROM user_bio_changes",
                [new("bio"), new("bio_links", Cast: LinesCast), new("previous_bio"), new("previous_bio_links", Cast: LinesCast), new("display_name", FilledFromVrchat: true)], Stage: "stage_bio", Table: "user_bio_changes", ContentWindow: TimeSpan.MaxValue),
        new CompareSpec("feed_avatar", "user_avatar_changes",
                """
                SELECT user_id, '', at, NULL::text, NULL::text, image_url, thumbnail_image_url, previous_image_url, previous_thumbnail_image_url, avatar_name, avatar_owner_id, nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_avatar ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, id::text, image_url, thumbnail_image_url, previous_image_url, previous_thumbnail_image_url, avatar_name, avatar_owner_id, nullif(display_name, '') FROM user_avatar_changes",
                [new("image_url"), new("thumbnail_image_url"), new("previous_image_url"), new("previous_thumbnail_image_url"), new("avatar_name", FilledFromVrchat: true), new("avatar_owner_id"), new("display_name", FilledFromVrchat: true)], Stage: "stage_avatar", Table: "user_avatar_changes", ContentWindow: TimeSpan.FromHours(1)),
    }.Concat(OtherSpecs()).ToDictionary(s => s.Target, s => s, StringComparer.Ordinal));

    private static readonly StageColumn[] VisitColumns =
        [Text("user_id"), Text("instance_location"), Time("joined_at"), Time("left_at"), Text("world_name"), Text("group_name"), Text("display_name"), Bool("own_stay")];

    private static readonly StageColumn[] UnidentifiedColumns = [Text("display_name"), Text("instance_location"), Time("joined_at"), Time("left_at")];

    /// <summary>
    /// The game log: the visits the import would write (the PC's own stays, and other players paired from
    /// their join and leave lines), against the rows this server stored from the same log. A visit is the
    /// same one by the import rules, including the delayed account stays in AlignAccountStaysAsync.
    /// </summary>
    private static readonly CompareSpec VisitSpec = new("gamelog_location + gamelog_join_leave", "stored_instance_visits (source game_log)",
        """
        SELECT user_id, instance_location, joined_at, NULL::text, NULL::text, (extract(epoch FROM left_at) * 1000)::bigint::text, nullif(world_name, ''), nullif(group_name, ''), nullif(display_name, '')
        FROM (SELECT DISTINCT ON (user_id, instance_location, joined_at) * FROM stage_visits ORDER BY user_id, instance_location, joined_at) f
        """,
        """
        SELECT user_id, instance_location, joined_at, NULL::text, id::text, (extract(epoch FROM left_at) * 1000)::bigint::text, nullif(world_name, ''), nullif(group_name, ''), nullif(display_name, '')
        FROM stored_instance_visits WHERE source = 'game_log'
        """,
        [new("left_at", 2000, Cast: TimeCast), new("world_name", FilledFromVrchat: true), new("group_name", FilledFromVrchat: true), new("display_name", FilledFromVrchat: true)],
        PairWindow: TimeSpan.FromSeconds(2), Stage: "stage_visits", Table: "stored_instance_visits");

    /// <summary>Players the log names only by display name; the name stands where the user id would.</summary>
    private static readonly CompareSpec UnidentifiedSpec = new("gamelog_join_leave (named only)", "unidentified_visits",
        """
        SELECT display_name, instance_location, joined_at, NULL::text, NULL::text, (extract(epoch FROM left_at) * 1000)::bigint::text
        FROM (SELECT DISTINCT ON (display_name, instance_location, joined_at) * FROM stage_unidentified_visits ORDER BY display_name, instance_location, joined_at) f
        """,
        "SELECT display_name, instance_location, joined_at, NULL::text, id::text, (extract(epoch FROM left_at) * 1000)::bigint::text FROM unidentified_visits",
        [new("left_at", 2000, Cast: TimeCast)], PairWindow: TimeSpan.FromSeconds(2), Stage: "stage_unidentified_visits", Table: "unidentified_visits");

    // The rest of the game log, one table to one. They have no user to group by (the player is a column), so the
    // thing that makes two rows the same event is the video, the portal's owner, the url or the line's text.
    private static readonly TimeSpan SameSecond = TimeSpan.FromSeconds(2);

    private static readonly CompareSpec VideoSpec = new("gamelog_video_play", "video_plays",
        """
        SELECT '', video_url, at, NULL::text, NULL::text, nullif(location, ''), user_id, nullif(video_name, ''), nullif(video_id, ''), nullif(display_name, '')
        FROM (SELECT DISTINCT ON (at, video_url) * FROM stage_video ORDER BY at, video_url) f
        """,
        "SELECT '', video_url, at, NULL::text, id::text, nullif(instance_location, ''), user_id, nullif(video_name, ''), nullif(video_id, ''), nullif(display_name, '') FROM video_plays",
        [new("location", Db: "instance_location"), new("user_id"), new("video_name"), new("video_id"), new("display_name", FilledFromVrchat: true)], PairWindow: SameSecond, Stage: "stage_video", Table: "video_plays");

    private static readonly CompareSpec PortalSpec = new("gamelog_portal_spawn", "portal_spawns",
        """
        SELECT '', coalesce(display_name, ''), at, NULL::text, NULL::text, nullif(location, ''), user_id, nullif(target, ''), nullif(target_world_name, '')
        FROM (SELECT DISTINCT ON (at, display_name) * FROM stage_portal ORDER BY at, display_name) f
        """,
        "SELECT '', coalesce(display_name, ''), at, NULL::text, id::text, nullif(instance_location, ''), user_id, nullif(target_instance_location, ''), nullif(target_world_name, '') FROM portal_spawns",
        [new("location", Db: "instance_location"), new("user_id"), new("target_instance_location"), new("target_world_name", FilledFromVrchat: true)], PairWindow: SameSecond, Stage: "stage_portal", Table: "portal_spawns");

    private static readonly CompareSpec ResourceSpec = new("gamelog_resource_load", "resource_loads",
        """
        SELECT '', url, at, NULL::text, NULL::text, nullif(location, ''), kind
        FROM (SELECT DISTINCT ON (at, url) * FROM stage_resource ORDER BY at, url) f
        """,
        "SELECT '', url, at, NULL::text, id::text, nullif(instance_location, ''), kind FROM resource_loads",
        [new("location", Db: "instance_location"), new("kind")], PairWindow: SameSecond, Stage: "stage_resource", Table: "resource_loads");

    private static readonly CompareSpec EventSpec = new("gamelog_event + gamelog_external", "game_log_events",
        """
        SELECT '', kind || chr(31) || data, at, NULL::text, NULL::text, nullif(location, ''), user_id, nullif(display_name, '')
        FROM (SELECT DISTINCT ON (at, kind, data) * FROM stage_events ORDER BY at, kind, data) f
        """,
        "SELECT '', kind || chr(31) || data, at, NULL::text, id::text, nullif(instance_location, ''), user_id, nullif(display_name, '') FROM game_log_events",
        [new("location", Db: "instance_location"), new("user_id"), new("display_name", FilledFromVrchat: true)], PairWindow: SameSecond, Stage: "stage_events", Table: "game_log_events");

    private static readonly StageColumn[] FriendLogColumns =
    [
        Text("owner_user_id"), Text("user_id"), Time("at"), Text("type"), Text("display_name"), Text("previous_display_name"),
        Text("trust_level"), Text("previous_trust_level"), Long("friend_number"),
    ];

    /// <summary>Every account's friend_log_history as it is, with the misspelt cancel type fixed; the specs below pick the kinds.</summary>
    private IEnumerable<object?[]> FriendLogRows(IEnumerable<LegacyAccount>? accounts = null) =>
        (accounts ?? _accounts).SelectMany(a => _src.Rows(a.Table("friend_log_history"), "created_at", "type", "user_id", "display_name", "previous_display_name", "trust_level", "previous_trust_level", "friend_number")
            .Where(r => r.Time(0) is not null && r.String(2) is not null)
            .Select(r => new object?[] { a.UserId, r.String(2), r.Time(0), r.String(1) == "CancelFriendRequst" ? "CancelFriendRequest" : r.String(1), r.String(3), r.String(4), r.String(5), r.String(6), r.Long(7) }));

    // The friend log has no time key. A name or trust change is the same change when it makes the same transition,
    // however far apart the two apps noticed it (the import's rule); a friendship starts and ends at a moment both
    // read from VRChat's list, so only an exact time is the same one; a request is exact too.
    private static readonly TimeSpan Always = TimeSpan.FromDays(36500);

    private static readonly CompareSpec[] FriendLogSpecs =
    [
        new("friend_log_history (DisplayName)", "user_display_name_changes",
            """
            SELECT user_id, previous_display_name || chr(31) || display_name, at, NULL::text, NULL::text, display_name
            FROM (SELECT DISTINCT ON (user_id, at, previous_display_name, display_name) * FROM stage_friend_log
                  WHERE type = 'DisplayName' AND previous_display_name IS NOT NULL AND display_name IS NOT NULL AND previous_display_name <> display_name
                  ORDER BY user_id, at, previous_display_name, display_name) f
            """,
            "SELECT user_id, previous_display_name || chr(31) || display_name, changed_at, NULL::text, id::text, display_name FROM user_display_name_changes",
            [new("display_name")], PairWindow: Always, Stage: "stage_friend_log", Table: "user_display_name_changes"),
        new("friend_log_history (TrustLevel)", "user_trust_changes",
            """
            SELECT user_id, previous_trust_level || chr(31) || trust_level, at, NULL::text, NULL::text, nullif(display_name, '')
            FROM (SELECT DISTINCT ON (user_id, at, previous_trust_level, trust_level) * FROM stage_friend_log
                  WHERE type = 'TrustLevel' AND previous_trust_level IS NOT NULL AND trust_level IS NOT NULL AND previous_trust_level <> trust_level
                  ORDER BY user_id, at, previous_trust_level, trust_level) f
            """,
            "SELECT user_id, previous_trust_level || chr(31) || trust_level, changed_at, NULL::text, id::text, nullif(display_name, '') FROM user_trust_changes",
            [new("display_name", FilledFromVrchat: true)], PairWindow: Always, Stage: "stage_friend_log", Table: "user_trust_changes"),
        new("friend_log_history (FriendRequest)", "friend_request_events",
            """
            SELECT user_id, owner_user_id || chr(31) || type, at, NULL::text, NULL::text, nullif(display_name, '')
            FROM (SELECT DISTINCT ON (owner_user_id, user_id, type, at) * FROM stage_friend_log
                  WHERE type IN ('FriendRequest', 'CancelFriendRequest') ORDER BY owner_user_id, user_id, type, at) f
            """,
            "SELECT target_user_id, owner_user_id || chr(31) || type, created_at, NULL::text, id::text, nullif(display_name, '') FROM friend_request_events",
            [new("display_name", FilledFromVrchat: true)], PairWindow: TimeSpan.FromSeconds(1), Stage: "stage_friend_log", Table: "friend_request_events"),
        new("friend_log_history (Friend)", "friendships (started_at)",
            """
            SELECT user_id, owner_user_id, at, NULL::text, NULL::text, nullif(friend_number, 0)::text, nullif(display_name, '')
            FROM (SELECT DISTINCT ON (owner_user_id, user_id, at) * FROM stage_friend_log WHERE type = 'Friend' ORDER BY owner_user_id, user_id, at) f
            """,
            """
            SELECT friend_user_id, owner_user_id, started_at,
                   CASE WHEN started_at = min(started_at) OVER (PARTITION BY owner_user_id)
                         AND count(*) OVER (PARTITION BY owner_user_id, started_at) > 1 THEN 'baseline' END,
                   id::text, friend_number::text, nullif(display_name, '') FROM friendships
            """,
            [new("friend_number", Cast: "u.v::integer"), new("display_name", FilledFromVrchat: true)],
            IgnoreUnpairedServerNote: "baseline", PairWindow: TimeSpan.FromSeconds(1), Stage: "stage_friend_log", Table: "friendships"),
        new("friend_log_history (Unfriend)", "friendships (ended_at)",
            """
            SELECT user_id, owner_user_id, at, NULL::text, NULL::text, nullif(display_name, '')
            FROM (SELECT DISTINCT ON (owner_user_id, user_id, at) * FROM stage_friend_log WHERE type = 'Unfriend' ORDER BY owner_user_id, user_id, at) f
            """,
            "SELECT friend_user_id, owner_user_id, ended_at, NULL::text, id::text, nullif(ended_display_name, '') FROM friendships WHERE ended_at IS NOT NULL",
            [new("display_name", FilledFromVrchat: true, Db: "ended_display_name")], PairWindow: TimeSpan.FromSeconds(1), Stage: "stage_friend_log", Table: "friendships"),
    ];

    // The original's handleNotification leaves self-sent and dotted v1 events and friend
    // requests out of SQLite. V2 has its own handler and does persist dotted types.
    private static string NotificationSelect(string source, string key) => $"""
        SELECT owner_user_id,
               CASE WHEN type = 'groupChange' THEN 'group:' || coalesce(details->>'groupId', sender_user_id, id)
                    ELSE 'id:' || id END,
               created_at,
               CASE WHEN type = 'boop' AND title <> '' THEN json_build_array(title, coalesce(v2_details->>'emojiId', details->>'emojiId'))::text END,
               CASE WHEN type <> 'groupChange' THEN {key} END,
               type, sender_user_id, nullif(message, '')
        FROM {source}
        WHERE version <> 1 OR (type NOT IN ('friendRequest', 'ignoredFriendRequest')
            AND position('.' in type) = 0 AND sender_user_id IS DISTINCT FROM owner_user_id)
        """;

    private static readonly CompareSpec NotificationSpec = new("notifications + notifications_v2", "notifications",
        NotificationSelect("(SELECT DISTINCT ON (owner_user_id, id) * FROM stage_notifications ORDER BY owner_user_id, id) f", "NULL::text"),
        NotificationSelect("notifications", "owner_user_id || chr(31) || id"),
        [new("type"), new("sender_user_id"), new("message")],
        Stage: "stage_notifications", Table: "notifications", KeyExpr: "t.owner_user_id || chr(31) || t.id");

    private IEnumerable<object?[]> NotificationRows() =>
        _accounts.SelectMany(a =>
        {
            var v1 = _report.Table(a.Table("notifications"), "(compared)");
            var v2 = _report.Table(a.Table("notifications_v2"), "(compared)");
            return NotificationV1Rows(a, v1).Concat(NotificationV2Rows(a, v2));
        });

    // The tables that hold state, not events: a row is the same one when its id is, whenever it was written, so they have no window.
    private static CompareSpec MemoSpec(string target, string key, string stage = "stage_memos") => new("memos", target,
        $"SELECT '', id, at, NULL::text, NULL::text, memo FROM (SELECT DISTINCT ON (id) * FROM {stage} ORDER BY id, at DESC) f",
        $"SELECT '', {key}, updated_at, NULL::text, {key}, memo FROM {target}",
        [new("memo")], PairWindow: Always, Stage: stage, Table: target, KeyExpr: $"t.{key}", Windowed: false);

    private static readonly CompareSpec UserMemoSpec = MemoSpec("user_memos", "user_id");
    private static readonly CompareSpec WorldMemoSpec = MemoSpec("world_memos", "world_id");
    private static readonly CompareSpec AvatarMemoSpec = MemoSpec("avatar_memos", "avatar_id");

    private static readonly CompareSpec NoteSpec = new("notes", "user_notes",
        """
        SELECT owner_user_id, target, coalesce(created_at, 'epoch'), NULL::text, NULL::text, nullif(note, '')
        FROM (SELECT DISTINCT ON (owner_user_id, target) * FROM stage_notes ORDER BY owner_user_id, target) f
        """,
        "SELECT owner_user_id, target_user_id, coalesce(created_at, 'epoch'), NULL::text, id, nullif(note, '') FROM user_notes",
        [new("note")], PairWindow: Always, Stage: "stage_notes", Table: "user_notes", KeyExpr: "t.id", Windowed: false);

    private static readonly CompareSpec ModerationSpec = new("moderation", "moderations_against",
        """
        SELECT owner_user_id, user_id, at, NULL::text, NULL::text, block::text, mute::text, nullif(display_name, '')
        FROM (SELECT DISTINCT ON (owner_user_id, user_id) * FROM stage_moderation ORDER BY owner_user_id, user_id) f
        """,
        "SELECT owner_user_id, user_id, updated_at, NULL::text, owner_user_id || chr(31) || user_id, block::text, mute::text, nullif(display_name, '') FROM moderations_against",
        [new("block", Cast: "u.v::boolean"), new("mute", Cast: "u.v::boolean"), new("display_name", FilledFromVrchat: true)],
        PairWindow: Always, Stage: "stage_moderation", Table: "moderations_against", KeyExpr: "t.owner_user_id || chr(31) || t.user_id", Windowed: false);

    // Which group a favorite is in is what can differ; a favorite in two groups is two rows on each side, paired in order.
    private static readonly CompareSpec FavoriteSpec = new("favorite_friend + favorite_world + favorite_avatar", "local_favorites",
        """
        SELECT owner, type || chr(31) || target, at, NULL::text, NULL::text, group_name
        FROM (SELECT DISTINCT ON (owner, type, group_name, target) * FROM stage_favorites ORDER BY owner, type, group_name, target) f
        """,
        "SELECT owner_user_id, type::text || chr(31) || target_id, created_at, NULL::text, NULL::text, group_name FROM local_favorites",
        [new("group_name", Overwritable: false)], PairWindow: Always, Stage: "stage_favorites", Table: "local_favorites", Windowed: false);

    private static readonly CompareSpec FavoriteGroupSpec = new("favorite_* group names", "local_favorite_groups",
        """
        SELECT owner, type || chr(31) || name, min(at), NULL::text, NULL::text FROM stage_favorite_groups GROUP BY owner, type, name
        """,
        "SELECT owner_user_id, type::text || chr(31) || name, created_at, NULL::text, NULL::text FROM local_favorite_groups",
        [], PairWindow: Always, Stage: "stage_favorite_groups", Table: "local_favorite_groups", Windowed: false);

    private static readonly CompareSpec PrintFavoriteSpec = new("favorite_print", "print_favorites",
        "SELECT owner, print_id, min(at), NULL::text, NULL::text FROM stage_prints GROUP BY owner, print_id",
        "SELECT owner_user_id, print_id, created_at, NULL::text, NULL::text FROM print_favorites",
        [], PairWindow: Always, Stage: "stage_prints", Table: "print_favorites", Windowed: false);

    // A cached avatar or world is VRChat's own answer, so every column is one the server refills; only a missing row or a stub is ever filled.
    private static CompareSpec CacheSpec(string target) => new(target == "avatars" ? "cache_avatar" : "cache_world", target,
        "SELECT '', id, added_at, NULL::text, NULL::text, name, author_id, release_status, nullif(description, '') FROM (SELECT DISTINCT ON (id) * FROM stage_cache ORDER BY id, added_at DESC) f",
        $"SELECT '', id, coalesce(fetched_at, first_seen_at), NULL::text, id, name, author_id, release_status, nullif(description, '') FROM {target} WHERE NOT is_stub",
        [new("name", FilledFromVrchat: true, Overwritable: false), new("author_id", FilledFromVrchat: true, Overwritable: false), new("release_status", FilledFromVrchat: true, Overwritable: false), new("description", FilledFromVrchat: true, Overwritable: false)],
        PairWindow: Always, Stage: "stage_cache", Table: target, Windowed: false);

    private static readonly CompareSpec AvatarCacheSpec = CacheSpec("avatars");
    private static readonly CompareSpec WorldCacheSpec = CacheSpec("worlds");

    /// <summary>Every table that is not a friend feed, by the spec the check and the import's choices share.</summary>
    private static IEnumerable<CompareSpec> OtherSpecs() =>
        [VisitSpec, UnidentifiedSpec, VideoSpec, PortalSpec, ResourceSpec, EventSpec, NotificationSpec, UserMemoSpec, WorldMemoSpec, AvatarMemoSpec, NoteSpec, ModerationSpec, FavoriteSpec, FavoriteGroupSpec, PrintFavoriteSpec, AvatarCacheSpec, WorldCacheSpec, .. FriendLogSpecs];

    private static Dictionary<string, CompareSpec> Specs => SpecTable.Value;

    private ServerUptime _uptime = ServerUptime.None;

    private IEnumerable<DateTimeOffset> FeedObservations()
    {
        foreach (var account in _accounts)
        foreach (var suffix in new[] { "feed_gps", "feed_online_offline", "feed_status", "feed_bio", "feed_avatar" })
        foreach (var row in _src.Rows(account.Table(suffix), "created_at"))
        {
            _ct.ThrowIfCancellationRequested();
            if (row.Time(0) is { } at) yield return at;
        }
    }

    private async Task CompareAsync()
    {
        _uptime = await ServerUptime.ReadAsync(_pg!, _ct);
        var live = LiveComparisonWindow.Create(_uptime, FeedObservations(), _options);
        await CompareOneAsync(NotificationColumns, NotificationRows(), NotificationSpec, live);
        await CompareLocalAsync();
        await CompareStoredStateAsync();
        foreach (var spec in FriendLogSpecs)
            await CompareOneAsync(FriendLogColumns, FriendLogRows(), spec);
        await CompareGameLogAsync();
        _report.Notes.Add(live is null
            ? "Live comparison unavailable. There was no usable overlap between recorded server runs and VRCX feed activity after the end margin."
            : $"Live comparisons estimate VRCX activity within {_options.MatchWindow.TotalSeconds} seconds of any friend feed observation during recorded server uptime. Quiet periods are excluded. Presence follows the server feed rules.");
        var tables = _accounts.Select(a => (Gps: _report.Table(a.Table("feed_gps"), "presence_events (kind location)"), OnlineOffline: _report.Table(a.Table("feed_online_offline"), "presence_events (kind online / offline)"), Account: a)).ToList();
        var made = new PresenceCounts();
        await CompareOneAsync(PresenceColumns, tables.SelectMany(t => PresenceRows(t.Account, t.Gps, t.OnlineOffline, made)), Specs["presence_events"], live);
        await CompareOneAsync(StatusColumns, ForEachAccount("feed_status", StatusRows), Specs["user_status_changes"], live);
        await CompareOneAsync(BioColumns, ForEachAccount("feed_bio", BioRows), Specs["user_bio_changes"], live);
        await CompareOneAsync(AvatarColumns, ForEachAccount("feed_avatar", AvatarRows), Specs["user_avatar_changes"], live);
    }

    /// <summary>Memos, notes, moderations, favorites and the caches: state the import adds to, compared by id and not by time.</summary>
    private async Task CompareLocalAsync()
    {
        var memoSpecs = new Dictionary<string, CompareSpec> { ["user_memos"] = UserMemoSpec, ["world_memos"] = WorldMemoSpec, ["avatar_memos"] = AvatarMemoSpec };
        foreach (var (table, key, target, kind) in MemoTables)
        {
            var report = _report.Table(table, "(compared)");
            await CompareOneAsync(MemoColumns, Rows(MemoRows(table, key, report), r => PrepareMemo(kind, r)), memoSpecs[target]);
        }
        var notes = _report.Table("notes", "(compared)");
        await CompareOneAsync(NoteColumns, Rows(_accounts.SelectMany(a => NoteRows(a, notes)), PrepareNote), NoteSpec);
        var moderation = _report.Table("moderation", "(compared)");
        await CompareOneAsync(ModerationColumns, Rows(_accounts.SelectMany(a => ModerationRows(a, moderation)), PrepareModeration), ModerationSpec);
        var groupNames = FavoriteGroupNames();
        var favoriteReport = _report.Table("favorites", "(compared)");
        await CompareOneAsync(FavoriteColumns, FavoriteTables.SelectMany(t => FavoriteRows(t.Table, t.Column, t.Type, favoriteReport, groupNames)), FavoriteSpec);
        await CompareOneAsync(FavoriteGroupColumns, FavoriteGroupRows(groupNames), FavoriteGroupSpec);
        await CompareOneAsync(PrintColumns, PrintRows(_report.Table("favorite_print", "(compared)")), PrintFavoriteSpec);
        foreach (var (table, target) in CacheTables)
            await CompareOneAsync(CacheColumns, Rows(CacheRows(table, _report.Table(table, "(compared)")), PrepareCache), target == "avatars" ? AvatarCacheSpec : WorldCacheSpec);
    }

    /// <summary>The visits and unidentified visits as the import would write them, found without writing anything.</summary>
    private async Task CompareGameLogAsync()
    {
        // A join line with a name and no id is matched to an id by the names the file knows, as the import does.
        CollectNames();
        var locationReport = _report.Table("gamelog_location", "(compared)");
        var joinReport = _report.Table("gamelog_join_leave", "(compared)");
        var joinLeave = ReadGameLog(locationReport, joinReport);
        AssignStayAccounts(joinLeave);
        var (players, unidentified) = PlayerRows(joinReport, joinLeave);
        await CompareOneAsync(VisitColumns, StayRows(locationReport).Concat(players), VisitSpec);
        await CompareOneAsync(UnidentifiedColumns, unidentified, UnidentifiedSpec);
        var video = _report.Table("gamelog_video_play", "(compared)");
        await CompareOneAsync(VideoColumns, Rows(VideoRows(video), PrepareVideo), VideoSpec);
        var portal = _report.Table("gamelog_portal_spawn", "(compared)");
        await CompareOneAsync(PortalColumns, Rows(PortalRows(portal), PreparePortal), PortalSpec);
        var resource = _report.Table("gamelog_resource_load", "(compared)");
        await CompareOneAsync(ResourceColumns, Rows(ResourceRows(resource), PrepareResource), ResourceSpec);
        var events = _report.Table("gamelog_event", "(compared)");
        var external = _report.Table("gamelog_external", "(compared)");
        await CompareOneAsync(EventColumns, Rows(EventRows(events).Concat(ExternalRows(external)), PrepareEvent), EventSpec);
    }

    private IEnumerable<object?[]> ForEachAccount(string suffix, Func<TableReport, LegacyAccount, IEnumerable<object?[]>> rows) =>
        _accounts.SelectMany(a => rows(_report.Table(a.Table(suffix), "(compared)"), a));

    private static CompareSpec LiveSpec(CompareSpec spec, LiveComparisonWindow live, bool local)
    {
        // Keep the raw rows for import review. For live parity, apply FeedService's transition
        // rules, including an active transition that actually took someone out of the game.
        if (spec.Target == "presence_events")
            spec = spec with
            {
                IgnoreUnpairedServerNote = null,
                ServerSelect = spec.ServerSelect + """
                     AND user_id NOT IN (SELECT user_id FROM accounts EXCEPT SELECT friend_user_id FROM friendships)
                     AND previous_state IS NOT NULL AND (
                        (kind = 'location' AND previous_state = 'online' AND previous_location IS DISTINCT FROM location
                            AND previous_location NOT IN ('', 'offline', 'offline:offline', 'traveling', 'traveling:traveling')
                            AND location NOT IN ('', 'offline', 'offline:offline', 'traveling', 'traveling:traveling'))
                        OR (kind IN ('offline', 'active') AND previous_state = 'online')
                        OR (kind = 'online' AND previous_state <> 'online'))
                    """,
            };
        if (spec.Target == "notifications")
            spec = spec with
            {
                ServerSelect = NotificationSelect("""
                    (SELECT * FROM notifications
                     WHERE type <> 'groupChange' OR sender_username IS NULL
                        OR message IS DISTINCT FROM ('Name changed from ' || sender_username || ' to ' || sender_username)) n
                    """, "owner_user_id || chr(31) || id"),
            };
        // Narrow the second sort in Postgres before it reads years of unrelated history.
        var fields = string.Concat(Enumerable.Range(0, spec.Columns.Length).Select(i => $", v{i}"));
        string Within(string select) => local ? FormattableString.Invariant(
            $"WITH events(uid, grp, observed, note, key{fields}) AS ({select}) SELECT * FROM events WHERE observed BETWEEN {live.From.UtcTicks} AND {live.To.UtcTicks}") : FormattableString.Invariant(
            $"SELECT * FROM ({select}) AS events(uid, grp, observed) WHERE observed BETWEEN TIMESTAMPTZ '{live.From:O}' AND TIMESTAMPTZ '{live.To:O}'");
        return spec with { FileSelect = Within(spec.FileSelect), ServerSelect = Within(spec.ServerSelect), Choosable = false };
    }

    /// <summary>Stages the rows of every account into one table, compares, and rolls back: the check never commits.</summary>
    private async Task CompareOneAsync(StageColumn[] columns, IEnumerable<object?[]> rows, CompareSpec spec, LiveComparisonWindow? live = null)
    {
        var pg = _pg!;
        await pg.BeginComparisonAsync(_ct);
        try
        {
            var staged = await pg.StageAsync(spec.Stage!, columns, rows, _ct);
            var aligned = spec == VisitSpec ? await AlignAccountStaysAsync(pg, spec.Stage!) : 0;
            var result = await TableComparer.CompareAsync(pg, spec, _options.MatchWindow, _options.CompareFrom, _options.CompareTo, _options.CompareSamples, _ct, uptime: _uptime);
            if (aligned > 0)
                result.Notes.Add($"{aligned} completed account stays matched by instance and both endpoints despite a delayed server join. The stored join times are preserved.");
            if (spec == NotificationSpec)
            {
                result.Notes.Add("V1 friend requests, dotted types and self-sent notifications are omitted as in VRCX. The live comparison also omits identical server renames. Group changes use the group, message and match window because each app assigns its own ID.");
                // Excluded rows are not duplicate copies.
                var distinct = await pg.QueryAsync("SELECT count(*) FROM (SELECT DISTINCT owner_user_id, id FROM stage_notifications) AS pairs", r => r.GetInt64(0), _ct);
                result.Folded = staged - distinct.Single();
            }
            else result.Folded = Math.Max(0, staged - result.FileRows);
            if (spec.Target == "friendships (started_at)")
                result.Notes.Add("A zero friend number in VRCX means unknown. As in the friend log, unpaired starts at an account's shared earliest timestamp are treated as its initial friend list.");
            _report.Comparisons.Add(result);
            if (live is not null)
            {
                var filtered = LiveSpec(spec, live, pg.Local);
                _report.LiveComparisons.Add(await TableComparer.CompareAsync(pg, filtered, _options.MatchWindow,
                    live.From, live.To, _options.CompareSamples, _ct, uptime: _uptime, live: live));
            }
        }
        finally
        {
            await pg.RollbackAsync();
            _refs.Clear();
        }
    }

    /// <summary>
    /// The guarded overwrite for one table, inside the import's own transaction and before its insert: the
    /// rows paired with the staged ones that differ in a column the owner chose get the file's value, and each
    /// old value goes into the report. A column the file holds nothing for is never written, so no value is
    /// emptied. Running first also means an overwritten row counts as present, so the insert does not add
    /// the file's version beside it.
    /// </summary>
    private async Task OverwriteAsync(PgTarget pg, string target, TableReport report, string? stage = null)
    {
        if (!_options.Overwrite.TryGetValue(target, out var choice)) return;
        var spec = Specs[target];
        // The import may stage the same table under another name (the stays and the players are two stages of one table).
        if (stage is not null && stage != spec.Stage) spec = spec with { FileSelect = spec.FileSelect.Replace(spec.Stage!, stage, StringComparison.Ordinal) };
        var chosen = choice.Columns.ToHashSet(StringComparer.Ordinal);
        var changes = new List<(string Key, string Column, string? Old, string New)>();
        void Collect(TableComparer.DifferingPair pair)
        {
            foreach (var (column, file, server) in pair.Columns)
            {
                if (!chosen.Contains(column) || file is null) continue;
                changes.Add((pair.ServerKey, column, server, file));
                _report.Overwritten.Add(new OverwrittenValue(target, pair.ServerKey, pair.UserId, pair.At, column, server, file));
            }
        }
        // No window: the check's margin is there so a row still being written is not called missing, and a row that has a partner is a partner anywhere.
        await TableComparer.CompareAsync(pg, spec, _options.MatchWindow, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 0, _ct, Collect);
        foreach (var column in chosen)
        {
            var wanted = changes.Where(c => c.Column == column).ToList();
            if (wanted.Count == 0) continue;
            // Every name below comes from the spec's own columns and table (validated before the run), never from the request.
            var compared = spec.Columns.Single(c => c.Name == column);
            var set = $"{compared.Db ?? compared.Name} = {compared.Cast ?? "u.v"}";
            var values = new NpgsqlParameter("vals", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = wanted.Select(c => c.New).ToArray() };
            if (spec.KeyExpr is { } key)
                await pg.ExecuteAsync($"UPDATE {spec.Table} t SET {set} FROM unnest(@ids, @vals) AS u(id, v) WHERE {key} = u.id", _ct,
                    new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = wanted.Select(c => c.Key).ToArray() }, values);
            else
                await pg.ExecuteAsync($"UPDATE {spec.Table} t SET {set} FROM unnest(@ids, @vals) AS u(id, v) WHERE t.id = u.id", _ct,
                    new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = wanted.Select(c => long.Parse(c.Key, System.Globalization.CultureInfo.InvariantCulture)).ToArray() }, values);
        }
        report.Updated += changes.Select(c => c.Key).Distinct().Count();
    }

    /// <summary>Whether the owner chose to leave this table out of the import.</summary>
    private bool Skipped(CompareSpec spec) => Skipped(spec.Target);

    private bool Skipped(string target) => _options.SkipTables.Contains(target);

    /// <summary>Why the choices are not safe to run, or null. Checked before anything is read or written, and by the endpoint before it starts a run.</summary>
    public static string? CheckChoices(LegacyImportOptions options)
    {
        foreach (var table in options.SkipTables)
            if (!Specs.TryGetValue(table, out var skipped) || !skipped.Choosable) return $"{table} cannot be skipped: it takes no choice ({string.Join(", ", Specs.Values.Where(s => s.Choosable).Select(s => s.Target))})";
        foreach (var (table, choice) in options.Overwrite)
        {
            if (!Specs.TryGetValue(table, out var feed) || !feed.Choosable) return $"{table} cannot be overwritten: it takes no choice ({string.Join(", ", Specs.Values.Where(s => s.Choosable).Select(s => s.Target))})";
            if (options.SkipTables.Contains(table)) return $"{table} is both skipped and overwritten";
            if (!string.Equals(choice.Confirm, table, StringComparison.Ordinal))
                return $"Overwriting {table} needs its name typed to confirm, and \"{choice.Confirm}\" is not it";
            if (choice.Columns.Count == 0) return $"Overwriting {table} needs the columns to overwrite named";
            foreach (var column in choice.Columns)
                if (feed.Columns.FirstOrDefault(c => c.Name == column) is not { Overwritable: true })
                    return $"{column} cannot be overwritten in {table}: it is not one of the compared text columns ({string.Join(", ", feed.Columns.Where(c => c.Overwritable).Select(c => c.Name))})";
        }
        return null;
    }

    private void ValidateChoices()
    {
        if (CheckChoices(_options) is { } why) throw new InvalidOperationException(why);
    }
}
