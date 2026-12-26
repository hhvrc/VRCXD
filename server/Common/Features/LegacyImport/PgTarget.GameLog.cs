namespace VRCX.Common.Features.LegacyImport;

public sealed partial class PgTarget
{

    internal Task<int> InsertUnidentifiedVisitsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO unidentified_visits (display_name, instance_location, joined_at, left_at)
            SELECT DISTINCT ON (s.display_name, s.instance_location, s.joined_at) s.display_name, s.instance_location, s.joined_at, s.left_at
            FROM stage_unidentified s
            WHERE NOT EXISTS (
                SELECT 1 FROM unidentified_visits t
                WHERE t.display_name = s.display_name AND t.instance_location = s.instance_location
                  AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds')
            """, ct);

    internal Task<int> CloseVisitsAsync(string stage, CancellationToken ct) =>
        ExecuteAsync($"""
            UPDATE stored_instance_visits t SET left_at = s.left_at
            FROM {stage} s
            WHERE t.user_id = s.user_id AND t.source = 'game_log' AND t.instance_location = s.instance_location
              AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds'
              AND t.left_at IS NULL AND s.left_at IS NOT NULL
            """, ct);

    internal Task<int> InsertVisitsAsync(string stage, CancellationToken ct) =>
        ExecuteAsync($"""
            INSERT INTO stored_instance_visits (user_id, instance_location, joined_at, left_at, source, display_name, world_name, group_name)
            SELECT DISTINCT ON (s.user_id, s.instance_location, s.joined_at)
                   s.user_id, s.instance_location, s.joined_at, s.left_at, 'game_log'::visit_source, s.display_name, s.world_name, s.group_name
            FROM {stage} s
            WHERE NOT EXISTS (
                SELECT 1 FROM stored_instance_visits t
                WHERE t.user_id = s.user_id AND t.source = 'game_log' AND t.instance_location = s.instance_location
                  AND t.joined_at BETWEEN s.joined_at - interval '2 seconds' AND s.joined_at + interval '2 seconds')
            """, ct);

    // A pipeline location can stand in for a missing Joining line. As in
    // GameLogIngestor, allow up to 30 seconds of startup delay, but only for
    // a closed stay whose end independently corroborates the match. Include
    // ordinary matches in both counts so a quick return cannot steal one.
    // Only the temporary copy changes. Keep the server's actual join time.
    internal Task<int> AlignAccountStaysAsync(string stage, CancellationToken ct) =>
        ExecuteAsync($"""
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
            """, ct);

    internal Task<int> InsertVideoPlaysAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO video_plays (at, instance_location, user_id, display_name, video_url, video_name, video_id)
            SELECT DISTINCT ON (s.at, s.video_url) s.at, s.location, s.user_id, s.display_name, s.video_url, s.video_name, s.video_id
            FROM stage_video s
            ON CONFLICT (at, video_url) DO NOTHING
            """, ct);

    internal Task<int> InsertPortalSpawnsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO portal_spawns (at, instance_location, user_id, display_name, target_instance_location, target_world_name)
            SELECT DISTINCT ON (s.at, s.display_name) s.at, s.location, s.user_id, s.display_name, s.target, s.target_world_name
            FROM stage_portal s
            WHERE NOT EXISTS (
                SELECT 1 FROM portal_spawns t
                WHERE t.at BETWEEN s.at - interval '2 seconds' AND s.at + interval '2 seconds'
                  AND t.instance_location IS NOT DISTINCT FROM s.location
                  AND (t.display_name IS NULL OR t.display_name IS NOT DISTINCT FROM s.display_name))
            """, ct);

    internal Task<int> InsertResourceLoadsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO resource_loads (at, instance_location, url, kind)
            SELECT DISTINCT ON (s.at, s.url) s.at, s.location, s.url, s.kind FROM stage_resource s
            ON CONFLICT (at, url) DO NOTHING
            """, ct);

    internal Task<int> InsertGameLogEventsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO game_log_events (at, instance_location, kind, data, user_id, display_name)
            SELECT DISTINCT ON (s.at, s.kind, s.data) s.at, s.location, s.kind, s.data, s.user_id, s.display_name
            FROM stage_events s
            WHERE NOT EXISTS (SELECT 1 FROM game_log_events t WHERE t.at = s.at AND t.kind = s.kind AND t.data = s.data)
            """, ct);
}
