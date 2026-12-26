using Npgsql;
using NpgsqlTypes;

namespace VRCX.Common.Features.LegacyImport;

// Replacing this server's history with the file's (LegacyImportOptions.ReplaceHistory). What the
// original logged as it watched (where friends went, what they changed, who came and went in the
// game) has no key: two apps watching the same friend log the same move seconds apart, and
// differently when one missed it. The import matches such rows within a window, which can leave a
// pair or drop a real row. Asked to, it deletes this server's rows of each kind inside the period
// covered by the file, and the file's rows take their place. What the server recorded after the file
// was taken stays, and so does everything with a real key (notifications, memos, favorites).
public sealed partial class LegacyImporter
{
    private sealed record HistoryKind(string Name, string Table, string Column, string? Where, HistorySpan Span, NpgsqlParameter? Owner = null);

    private sealed record HistorySpan(DateTimeOffset? First, DateTimeOffset? Last, string[]? Users);

    private async Task ReplaceHistoryAsync()
    {
        HistorySpan Range(bool byUser, string[] tables, params string[] types)
        {
            DateTimeOffset? first = null, last = null;
            var users = new HashSet<string>(StringComparer.Ordinal);
            string[] columns = types.Length > 0 ? ["created_at", "user_id", "type"] : byUser ? ["created_at", "user_id"] : ["created_at"];
            foreach (var table in tables)
                foreach (var r in _src.Rows(table, columns))
                {
                    if (r.Time(0) is not { } at) continue;
                    if (types.Length > 0 && !types.Contains(r.String(2))) continue;
                    if (byUser)
                    {
                        if (r.String(1) is not { Length: > 0 } id) continue;
                        users.Add(id);
                    }
                    if (first is null || at < first) first = at;
                    if (last is null || at > last) last = at;
                }
            return new(first, last, byUser ? users.ToArray() : null);
        }
        string[] Feeds(string feed) => _accounts.Select(a => a.Table(feed)).ToArray();

        var friendLogs = Feeds("friend_log_history");
        List<HistoryKind> kinds =
        [
            new("friends' locations and online/offline", "presence_events", "at", null, Range(true, [.. Feeds("feed_gps"), .. Feeds("feed_online_offline")])),
            new("status changes", "user_status_changes", "changed_at", null, Range(true, Feeds("feed_status"))),
            new("bio changes", "user_bio_changes", "changed_at", null, Range(true, Feeds("feed_bio"))),
            new("avatar changes", "user_avatar_changes", "changed_at", null, Range(true, Feeds("feed_avatar"))),
            new("display name changes", "user_display_name_changes", "changed_at", null, Range(true, friendLogs, "DisplayName")),
            new("trust changes", "user_trust_changes", "changed_at", null, Range(true, friendLogs, "TrustLevel")),
            new("game log visits", "stored_instance_visits", "joined_at", "source = 'game_log'", Range(false, ["gamelog_location", "gamelog_join_leave"])),
            new("unidentified game log visits", "unidentified_visits", "joined_at", null, Range(false, ["gamelog_join_leave"])),
            new("video plays", "video_plays", "at", null, Range(false, ["gamelog_video_play"])),
            new("portal spawns", "portal_spawns", "at", null, Range(false, ["gamelog_portal_spawn"])),
            new("resource loads", "resource_loads", "at", null, Range(false, ["gamelog_resource_load"])),
            // Only the kinds the file has: the server's own game log records others the original did not.
            new("game log events", "game_log_events", "at", "kind = 'Event'", Range(false, ["gamelog_event"])),
            new("external game log events", "game_log_events", "at", "kind = 'External'", Range(false, ["gamelog_external"])),
        ];
        foreach (var account in _accounts)
            kinds.Add(new($"friend requests of {account.UserId}", "friend_request_events", "created_at", "owner_user_id = @owner",
                Range(false, [account.Table("friend_log_history")], "FriendRequest", "CancelFriendRequest", "CancelFriendRequst"), Owner(account)));

        // The visit table is shared with other sources. Its choice names the game-log subset.
        kinds.RemoveAll(k => Skipped(k.Table == "stored_instance_visits" ? VisitSpec.Target : k.Table));

        if (_pg is null)
        {
            foreach (var kind in kinds.Where(k => k.Span.Last is not null))
                _report.Notes.Add($"replace history: would delete this server's {kind.Name} from {kind.Span.First:u} through {kind.Span.Last:u}");
            return;
        }

        await _pg.BeginAsync(_ct);
        try
        {
            foreach (var kind in kinds.Where(k => k.Span.Last is not null))
            {
                var until = new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = kind.Span.Last!.Value.UtcDateTime };
                var where = kind.Where is null ? "" : $" AND {kind.Where}";
                var since = new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = kind.Span.First!.Value.UtcDateTime };
                List<NpgsqlParameter> parameters = [since, until];
                if (kind.Owner is not null) parameters.Add(kind.Owner);
                if (kind.Span.Users is { } users)
                {
                    where += " AND user_id = ANY(@users)";
                    parameters.Add(new NpgsqlParameter("users", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = users });
                }
                var deleted = await _pg.ExecuteAsync($"DELETE FROM {kind.Table} WHERE {kind.Column} BETWEEN @since AND @until{where}", _ct, parameters.ToArray());
                _report.Notes.Add($"replace history: deleted {deleted} of this server's {kind.Name} from {kind.Span.First:u} through {kind.Span.Last:u}");
            }
            await _pg.CommitAsync(_ct);
        }
        catch
        {
            await _pg.RollbackAsync();
            throw;
        }
    }
}
