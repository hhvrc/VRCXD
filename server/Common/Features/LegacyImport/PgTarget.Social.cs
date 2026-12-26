namespace VRCX.Common.Features.LegacyImport;

public sealed partial class PgTarget
{
    internal Task<int> InsertFriendRequestsAsync(string ownerId, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO friend_request_events (owner_user_id, target_user_id, display_name, type, created_at)
            SELECT DISTINCT ON (s.target, s.type, s.at) @owner, s.target, s.display_name, s.type, s.at FROM stage_requests s
            WHERE NOT EXISTS (SELECT 1 FROM friend_request_events t WHERE t.owner_user_id = @owner AND t.target_user_id = s.target AND t.type = s.type AND t.created_at = s.at)
            """, ct, Owner(ownerId));

    internal Task<int> InsertAvatarUsagesAsync(string ownerId, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO avatar_usages (owner_user_id, avatar_id, last_used_at, time_spent)
            SELECT DISTINCT ON (s.avatar_id) @owner, s.avatar_id, s.at, s.time FROM stage_avatar_history s
            ON CONFLICT (owner_user_id, avatar_id) DO NOTHING
            """, ct, Owner(ownerId));

    internal Task<int> UpdateAvatarUsagesAsync(string ownerId, CancellationToken ct) =>
        ExecuteBoundAsync("""
            UPDATE avatar_usages t SET last_used_at = GREATEST(t.last_used_at, s.at), time_spent = GREATEST(t.time_spent, s.time)
            FROM stage_avatar_history s
            WHERE t.owner_user_id = @owner AND t.avatar_id = s.avatar_id AND (t.last_used_at < s.at OR t.time_spent < s.time)
            """, ct, Owner(ownerId));

    internal Task<int> InsertMutualLinksAsync(string ownerId, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO mutual_friend_links (owner_user_id, friend_user_id, mutual_user_id, fetched_at)
            SELECT DISTINCT ON (s.friend_id, s.mutual_id) @owner, s.friend_id, s.mutual_id, s.at FROM stage_links s
            ON CONFLICT (owner_user_id, friend_user_id, mutual_user_id) DO NOTHING
            """, ct, Owner(ownerId));

    internal Task<int> InsertMutualMetadataAsync(string ownerId, CancellationToken ct) =>
        ExecuteBoundAsync("""
            INSERT INTO mutual_graph_meta (owner_user_id, friend_user_id, last_fetched_at, opted_out)
            SELECT @owner, s.friend_id, s.at, s.opted_out FROM stage_meta s
            ON CONFLICT (owner_user_id, friend_user_id) DO NOTHING
            """, ct, Owner(ownerId));

    internal Task<int> InsertModerationsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO moderations_against (owner_user_id, user_id, display_name, block, mute, updated_at)
            SELECT DISTINCT ON (s.user_id) s.owner_user_id, s.user_id, s.display_name, s.block, s.mute, s.at FROM stage_moderation s
            ON CONFLICT (owner_user_id, user_id) DO NOTHING
            """, ct);

    internal Task<int> InsertUserNotesAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO user_notes (id, owner_user_id, target_user_id, note, created_at, fetched_at)
            SELECT DISTINCT ON (s.target) s.id, s.owner_user_id, s.target, s.note, s.created_at, coalesce(s.created_at, now()) FROM stage_notes s
            WHERE NOT EXISTS (SELECT 1 FROM user_notes t WHERE t.owner_user_id = s.owner_user_id AND t.target_user_id = s.target)
            ON CONFLICT (id) DO NOTHING
            """, ct);

    internal Task<int> UpdateBiosAsync(CancellationToken ct) =>
        ExecuteAsync("""
            UPDATE users u SET bio = s.bio, bio_links = s.bio_links, profile_fetched_at = s.at
            FROM stage_profile s
            WHERE u.id = s.user_id AND (u.profile_fetched_at IS NULL OR u.profile_fetched_at < s.at)
            """, ct);

    internal async Task<long> CountNotificationsAsync(CancellationToken ct) =>
        (await QueryAsync("SELECT count(*) FROM (SELECT DISTINCT owner_user_id, id FROM stage_notifications) AS pairs", r => r.GetInt64(0), ct)).Single();

    internal Task<int> InsertNotificationsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO notifications (id, owner_user_id, version, type, sender_user_id, sender_username, receiver_user_id, title, message, image_url, link, link_text,
                                       details, responses, v2_details, seen, hidden, log_hidden, created_at, updated_at, expires_at, fetched_at)
            SELECT DISTINCT ON (s.id) s.id, s.owner_user_id, s.version, s.type, s.sender_user_id, s.sender_username, s.receiver_user_id, s.title, coalesce(s.message, ''), s.image_url,
                   s.link, s.link_text, s.details, s.responses, s.v2_details, s.seen, s.hidden, false, s.created_at, s.updated_at, s.expires_at, s.created_at
            FROM stage_notifications s
            ON CONFLICT (owner_user_id, id) DO NOTHING
            """, ct);
}
