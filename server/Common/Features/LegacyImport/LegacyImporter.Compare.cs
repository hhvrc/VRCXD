namespace VRCX.Common.Features.LegacyImport;

// The check: the same feed rows the import would stage, read against what this server holds, with
// nothing written. The staging, the keys and the row mapping are the import's own, so "the same row"
// has one definition.
public sealed partial class LegacyImporter
{
    private static readonly CompareColumn[] PresenceCompared =
    [
        new("location"), new("previous_location"), new("duration", 5000), new("display_name", FilledFromVrchat: true), new("world_name", FilledFromVrchat: true), new("group_name", FilledFromVrchat: true),
    ];

    private async Task CompareAsync()
    {
        var tables = _accounts.Select(a => (Gps: _report.Table(a.Table("feed_gps"), "presence_events (kind location)"), OnlineOffline: _report.Table(a.Table("feed_online_offline"), "presence_events (kind online / offline)"), Account: a)).ToList();
        var made = new PresenceCounts();
        await CompareOneAsync("stage_presence", PresenceColumns, _accounts.Count == 0 ? [] : tables.SelectMany(t => PresenceRows(t.Account, t.Gps, t.OnlineOffline, made)),
            new CompareSpec("feed_gps + feed_online_offline", "presence_events",
                """
                SELECT user_id, CASE kind WHEN 'location' THEN 'location:' || coalesce(location, '') ELSE kind END, at, NULL::text,
                       nullif(location, ''), nullif(previous_location, ''), (extract(epoch FROM duration) * 1000)::bigint::text, nullif(display_name, ''), nullif(world_name, ''), nullif(group_name, '')
                FROM (SELECT DISTINCT ON (user_id, at, kind) * FROM stage_presence ORDER BY user_id, at, kind) f
                """,
                """
                SELECT user_id, CASE kind::text WHEN 'location' THEN 'location:' || coalesce(location, '') WHEN 'active' THEN 'offline' ELSE kind::text END, at,
                       CASE WHEN kind::text = 'active' THEN 'active' END,
                       nullif(location, ''), nullif(previous_location, ''), (extract(epoch FROM duration_at_previous) * 1000)::bigint::text, nullif(display_name, ''), nullif(world_name, ''), nullif(group_name, '')
                FROM presence_events WHERE kind::text IN ('location', 'online', 'offline', 'active')
                """,
                PresenceCompared, IgnoreUnpairedServerNote: "active"));

        await CompareOneAsync("stage_status", StatusColumns, ForEachAccount("feed_status", StatusRows),
            new CompareSpec("feed_status", "user_status_changes",
                """
                SELECT user_id, '', at, NULL::text, status, nullif(status_description, ''), previous_status, nullif(previous_status_description, ''), nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_status ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, status, nullif(status_description, ''), previous_status, nullif(previous_status_description, ''), nullif(display_name, '') FROM user_status_changes",
                [new("status"), new("status_description"), new("previous_status"), new("previous_status_description"), new("display_name", FilledFromVrchat: true)]));

        await CompareOneAsync("stage_bio", BioColumns, ForEachAccount("feed_bio", BioRows),
            new CompareSpec("feed_bio", "user_bio_changes",
                """
                SELECT user_id, '', at, NULL::text, bio, nullif(array_to_string(bio_links, E'\n'), ''), previous_bio, nullif(array_to_string(previous_bio_links, E'\n'), ''), nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_bio ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, bio, nullif(array_to_string(bio_links, E'\n'), ''), previous_bio, nullif(array_to_string(previous_bio_links, E'\n'), ''), nullif(display_name, '') FROM user_bio_changes",
                [new("bio"), new("bio_links"), new("previous_bio"), new("previous_bio_links"), new("display_name", FilledFromVrchat: true)]));

        await CompareOneAsync("stage_avatar", AvatarColumns, ForEachAccount("feed_avatar", AvatarRows),
            new CompareSpec("feed_avatar", "user_avatar_changes",
                """
                SELECT user_id, '', at, NULL::text, image_url, thumbnail_image_url, previous_image_url, previous_thumbnail_image_url, avatar_name, avatar_owner_id, nullif(display_name, '')
                FROM (SELECT DISTINCT ON (user_id, at) * FROM stage_avatar ORDER BY user_id, at) f
                """,
                "SELECT user_id, '', changed_at, NULL::text, image_url, thumbnail_image_url, previous_image_url, previous_thumbnail_image_url, avatar_name, avatar_owner_id, nullif(display_name, '') FROM user_avatar_changes",
                [new("image_url"), new("thumbnail_image_url"), new("previous_image_url"), new("previous_thumbnail_image_url"), new("avatar_name", FilledFromVrchat: true), new("avatar_owner_id"), new("display_name", FilledFromVrchat: true)]));
    }

    private IEnumerable<object?[]> ForEachAccount(string suffix, Func<TableReport, LegacyAccount, IEnumerable<object?[]>> rows) =>
        _accounts.SelectMany(a => rows(_report.Table(a.Table(suffix), "(compared)"), a));

    /// <summary>Stages the rows of every account into one table, compares, and rolls back: the check never commits.</summary>
    private async Task CompareOneAsync(string stage, StageColumn[] columns, IEnumerable<object?[]> rows, CompareSpec spec)
    {
        var pg = _pg!;
        await pg.BeginAsync(_ct);
        try
        {
            var staged = await pg.StageAsync(stage, columns, rows, _ct);
            var result = await TableComparer.CompareAsync(pg, spec, _options.MatchWindow, _options.CompareFrom, _options.CompareTo, _options.CompareSamples, _ct);
            result.Folded = Math.Max(0, staged - result.FileRows);
            _report.Comparisons.Add(result);
        }
        finally
        {
            await pg.RollbackAsync();
            _refs.Clear();
        }
    }
}
