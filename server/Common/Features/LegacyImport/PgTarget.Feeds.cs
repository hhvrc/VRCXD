using VRCX.Common.Services.Presence;

namespace VRCX.Common.Features.LegacyImport;

public sealed partial class PgTarget
{
    internal async Task<int> InsertPresenceAsync(TimeSpan window, CancellationToken ct)
    {
        if (!Local)
        {
            var months = await QueryAsync("SELECT DISTINCT date_trunc('month', at, 'UTC') FROM stage_presence", rd => rd.GetFieldValue<DateTimeOffset>(0), ct);
            foreach (var month in months) await PresencePartitionService.EnsureMonthAsync(Db, month, ct);
        }
        return await ExecuteBoundAsync("""
            INSERT INTO presence_events (user_id, at, kind, location, previous_location, instance_location, previous_state, duration_at_previous, display_name, world_name, group_name)
            SELECT DISTINCT ON (s.user_id, s.at, s.kind)
                   s.user_id, s.at, s.kind::presence_kind, s.location, s.previous_location, s.instance_location, s.previous_state::user_state, s.duration,
                   s.display_name, s.world_name, s.group_name
            FROM stage_presence s
            WHERE NOT EXISTS (
                SELECT 1 FROM presence_events t
                WHERE t.user_id = s.user_id AND t.at BETWEEN s.at - @w AND s.at + @w
                  AND (t.kind = s.kind::presence_kind OR (s.kind = 'offline' AND t.kind = 'active'))
                  AND (s.kind <> 'location' OR t.location IS NOT DISTINCT FROM s.location))
            """, ct, Window(window));
    }

    internal Task<int> InsertStatusChangesAsync(TimeSpan window, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO user_status_changes (user_id, changed_at, status, status_description, previous_status, previous_status_description, display_name)
            SELECT DISTINCT ON (s.user_id, s.at) s.user_id, s.at, s.status, s.status_description, s.previous_status, s.previous_status_description, s.display_name
            FROM stage_status s
            WHERE NOT EXISTS (
                SELECT 1 FROM user_status_changes t
                WHERE t.user_id = s.user_id AND t.changed_at BETWEEN s.at - @w AND s.at + @w
                  AND t.status = s.status AND coalesce(t.status_description, '') = coalesce(s.status_description, ''))
            """, ct, Window(window));

    internal Task<int> InsertBioChangesAsync(TimeSpan window, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO user_bio_changes (user_id, changed_at, bio, bio_links, previous_bio, previous_bio_links, display_name)
            SELECT DISTINCT ON (s.user_id, s.at) s.user_id, s.at, s.bio, s.bio_links, s.previous_bio, s.previous_bio_links, s.display_name
            FROM stage_bio s
            WHERE NOT EXISTS (
                SELECT 1 FROM user_bio_changes t
                WHERE t.user_id = s.user_id AND t.changed_at BETWEEN s.at - @w AND s.at + @w
                  AND coalesce(t.bio, '') = coalesce(s.bio, ''))
            """, ct, Window(window));

    internal Task<int> InsertAvatarChangesAsync(TimeSpan window, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO user_avatar_changes (user_id, changed_at, image_url, thumbnail_image_url, previous_image_url, previous_thumbnail_image_url,
                                             avatar_name, avatar_owner_id, avatar_id, display_name)
            SELECT DISTINCT ON (s.user_id, s.at) s.user_id, s.at, s.image_url, s.thumbnail_image_url, s.previous_image_url, s.previous_thumbnail_image_url,
                   s.avatar_name, s.avatar_owner_id, (SELECT a.id FROM avatars a WHERE a.image_url = s.image_url LIMIT 1), s.display_name
            FROM stage_avatar s
            WHERE NOT EXISTS (
                SELECT 1 FROM user_avatar_changes t
                WHERE t.user_id = s.user_id AND t.changed_at BETWEEN s.at - @w AND s.at + @w
                  AND t.image_url IS NOT DISTINCT FROM s.image_url)
            """, ct, Window(window));
}
