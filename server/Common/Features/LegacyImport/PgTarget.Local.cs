namespace VRCX.Common.Features.LegacyImport;

public sealed partial class PgTarget
{

    internal Task<int> UpdateCachedStubsAsync(string target, CancellationToken ct) =>
        ExecuteAsync($"""
            UPDATE {target} t SET name = s.name, description = s.description, author_id = s.author_id, author_name = s.author_name,
                image_url = s.image_url, thumbnail_image_url = s.thumbnail_image_url, release_status = s.release_status, version = s.version,
                created_at = s.created_at, updated_at = s.updated_at, is_stub = false, fetched_at = s.added_at,
                first_seen_at = LEAST(t.first_seen_at, s.added_at)
            FROM stage_cache s WHERE t.id = s.id AND t.is_stub
            """, ct);

    internal Task<int> InsertCachedItemsAsync(string target, CancellationToken ct) =>
        ExecuteAsync($"""
            INSERT INTO {target} (id, name, description, author_id, author_name, image_url, thumbnail_image_url, release_status, tags, version,
                                  featured, platforms, created_at, updated_at, is_stub, first_seen_at, fetched_at)
            SELECT DISTINCT ON (s.id) s.id, s.name, s.description, s.author_id, s.author_name, s.image_url, s.thumbnail_image_url, s.release_status, ARRAY[]::text[], s.version,
                   false, ARRAY[]::text[], s.created_at, s.updated_at, false, s.added_at, s.added_at
            FROM stage_cache s
            ON CONFLICT (id) DO NOTHING
            """, ct);

    internal Task<int> InsertMemosAsync(string target, string key, CancellationToken ct) =>
        ExecuteAsync($"""
            INSERT INTO {target} ({key}, memo, updated_at)
            SELECT DISTINCT ON (s.id) s.id, s.memo, s.at FROM stage_memos s
            ON CONFLICT ({key}) DO NOTHING
            """, ct);

    internal Task<int> UpdateMemosAsync(string target, string key, CancellationToken ct) =>
        ExecuteAsync($"""
            UPDATE {target} t SET memo = s.memo, updated_at = s.at FROM stage_memos s
            WHERE t.{key} = s.id AND t.updated_at < s.at
            """, ct);

    internal Task<int> InsertAvatarTagsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO avatar_tags (avatar_id, tag, color) SELECT DISTINCT ON (s.avatar_id, s.tag) s.avatar_id, s.tag, s.color FROM stage_tags s
            ON CONFLICT (avatar_id, tag) DO NOTHING
            """, ct);

    internal Task<int> InsertLocalFavoritesAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO local_favorites (owner_user_id, type, group_name, target_id, created_at)
            SELECT DISTINCT ON (s.owner, s.type, s.group_name, s.target) s.owner, s.type::favorite_type, s.group_name, s.target, s.at FROM stage_favorites s
            ON CONFLICT (owner_user_id, type, group_name, target_id) DO NOTHING
            """, ct);

    internal Task<int> InsertFavoriteGroupsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO local_favorite_groups (owner_user_id, type, name, created_at)
            SELECT s.owner, s.type::favorite_type, s.name, min(s.at) FROM stage_favorite_groups s GROUP BY s.owner, s.type, s.name
            ON CONFLICT (owner_user_id, type, name) DO NOTHING
            """, ct);

    internal Task<int> InsertPrintFavoritesAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO print_favorites (owner_user_id, print_id, created_at)
            SELECT DISTINCT ON (s.owner, s.print_id) s.owner, s.print_id, s.at FROM stage_prints s
            ON CONFLICT (owner_user_id, print_id) DO NOTHING
            """, ct);

    internal Task<int> InsertLegacySettingsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO legacy_settings (key, value, imported_at) SELECT s.key, s.value, now() FROM stage_configs s
            ON CONFLICT (key) DO NOTHING
            """, ct);

    internal Task<int> UpdateLegacySettingsAsync(CancellationToken ct) =>
        ExecuteAsync("""
            UPDATE legacy_settings t SET value = s.value, imported_at = now() FROM stage_configs s WHERE t.key = s.key AND t.value <> s.value
            """, ct);
}
