namespace VRCX.Common.Features.LegacyImport;

// The friend feeds: where friends went (GPS, online/offline) and what they changed (status, bio,
// avatar). The original kept a copy per account; here they are facts about the friend, stored once.
public sealed partial class LegacyImporter
{
    private async Task FeedsAsync(LegacyAccount account)
    {
        if (!_options.SkipTables.Contains("presence_events")) await PresenceAsync(account);
        if (!_options.SkipTables.Contains("user_status_changes")) await StatusAsync(account);
        if (!_options.SkipTables.Contains("user_bio_changes")) await BioAsync(account);
        if (!_options.SkipTables.Contains("user_avatar_changes")) await AvatarFeedAsync(account);
    }

    /// <summary>
    /// feed_gps and feed_online_offline -> presence_events, the way VrchatStore.ApplyPresenceAsync
    /// writes them: GPS is a location event from previous_location (time = how long they were
    /// there), Online an online event at the location, Offline an offline event leaving the
    /// location (time = how long they were there). The original's world and group names are kept
    /// with the row; for Offline they name the place left.
    /// </summary>
    private async Task PresenceAsync(LegacyAccount account)
    {
        var gps = _report.Table(account.Table("feed_gps"), "presence_events (kind location)");
        var onlineOffline = _report.Table(account.Table("feed_online_offline"), "presence_events (kind online / offline)");
        var made = new PresenceCounts();
        var source = PresenceRows(account, gps, onlineOffline, made);
        var columns = PresenceColumns;
        var counts = new TableReport("", "");
        await BulkAsync(counts, "stage_presence", columns, Rows(source, r =>
        {
            var at = (DateTimeOffset)r[1]!;
            _refs.User((string)r[0]!, r[8] as string, at);
            r[5] = r[5] is string tag ? _refs.Instance(tag, at, r[9] as string, r[10] as string) : null;
        }), async pg =>
        {
            await OverwriteAsync(pg, "presence_events", counts);
            counts.Inserted += await pg.InsertPresenceAsync(_options.MatchWindow, _ct);
        });
        // One staging table carried both feeds; the insert count is shared out in proportion.
        var gpsCount = made.Gps;
        var onlineOfflineCount = made.OnlineOffline;
        var total = gpsCount + onlineOfflineCount;
        gps.Candidates += gpsCount;
        onlineOffline.Candidates += onlineOfflineCount;
        if (counts.Inserted is { } inserted)
        {
            var gpsShare = total == 0 ? 0 : (long)Math.Round(inserted * (double)gpsCount / total);
            gps.Inserted = (gps.Inserted ?? 0) + gpsShare;
            onlineOffline.Inserted = (onlineOffline.Inserted ?? 0) + inserted - gpsShare;
            if (inserted != total && inserted != 0)
                _report.Notes.Add($"{account.Table("feed_gps")}/{account.Table("feed_online_offline")}: inserted is one count for both tables ({inserted}), split in proportion");
        }
    }

    private sealed class PresenceCounts
    {
        public long Gps, OnlineOffline;
    }

    private static readonly StageColumn[] PresenceColumns =
    [
        Text("user_id"), Time("at"), Text("kind"), Text("location"), Text("previous_location"), Text("instance_location"), Text("previous_state"),
        Interval("duration"), Text("display_name"), Text("world_name"), Text("group_name"),
    ];

    /// <summary>One account's feed_gps and feed_online_offline as staged presence rows. Shared by the import and the check, so both mean the same by a row.</summary>
    private IEnumerable<object?[]> PresenceRows(LegacyAccount account, TableReport gps, TableReport onlineOffline, PresenceCounts made)
    {
        foreach (var r in _src.Rows(account.Table("feed_gps"), "created_at", "user_id", "display_name", "location", "world_name", "previous_location", "time", "group_name"))
        {
            gps.Read++;
            if (r.Time(0) is not { } at || r.String(1) is not { } userId)
            {
                gps.Skip("no created_at or user_id");
                continue;
            }
            var location = r.Raw(3) ?? "";
            made.Gps++;
            yield return [userId, at, "location", location, r.String(5), location, "online", Milliseconds(r.Long(6)), r.String(2), r.String(4), r.String(7)];
        }
        foreach (var r in _src.Rows(account.Table("feed_online_offline"), "created_at", "user_id", "display_name", "type", "location", "world_name", "time", "group_name"))
        {
            onlineOffline.Read++;
            if (r.Time(0) is not { } at || r.String(1) is not { } userId)
            {
                onlineOffline.Skip("no created_at or user_id");
                continue;
            }
            var location = r.Raw(4) ?? "";
            switch (r.String(3))
            {
                case "Online":
                    made.OnlineOffline++;
                    yield return [userId, at, "online", location, null, location, "offline", null, r.String(2), r.String(5), r.String(7)];
                    break;
                case "Offline":
                    made.OnlineOffline++;
                    yield return [userId, at, "offline", "offline", location, null, "online", Milliseconds(r.Long(6)), r.String(2), r.String(5), r.String(7)];
                    break;
                default:
                    onlineOffline.Skip($"unknown type {r.String(3)}");
                    break;
            }
        }
    }

    private static readonly StageColumn[] StatusColumns =
        [Text("user_id"), Time("at"), Text("status"), Text("status_description"), Text("previous_status"), Text("previous_status_description"), Text("display_name")];

    private IEnumerable<object?[]> StatusRows(TableReport report, LegacyAccount account) =>
        FeedRows(report, account.Table("feed_status"), ["status", "status_description", "previous_status", "previous_status_description"],
            (r, userId, at) => [userId, at, r.Raw(3) ?? "", r.Raw(4), r.Raw(5) ?? "", r.Raw(6), r.String(2)]);

    /// <summary>feed_status -> user_status_changes.</summary>
    private async Task StatusAsync(LegacyAccount account)
    {
        var report = _report.Table(account.Table("feed_status"), "user_status_changes");
        await BulkAsync(report, "stage_status", StatusColumns, StatusRows(report, account), async pg =>
            {
                await OverwriteAsync(pg, "user_status_changes", report);
                report.Inserted += await pg.InsertStatusChangesAsync(_options.MatchWindow, _ct);
            });
    }

    private static readonly StageColumn[] BioColumns =
        [Text("user_id"), Time("at"), Text("bio"), TextArray("bio_links"), Text("previous_bio"), TextArray("previous_bio_links"), Text("display_name")];

    private IEnumerable<object?[]> BioRows(TableReport report, LegacyAccount account) =>
        FeedRows(report, account.Table("feed_bio"), ["bio", "previous_bio", "bio_links", "previous_bio_links"],
            (r, userId, at) => [userId, at, r.Raw(3), StringArray(r.Raw(5)), r.Raw(4), StringArray(r.Raw(6)), r.String(2)]);

    /// <summary>feed_bio -> user_bio_changes (bio_links, JSON in the original, become text[]).</summary>
    private async Task BioAsync(LegacyAccount account)
    {
        var report = _report.Table(account.Table("feed_bio"), "user_bio_changes");
        await BulkAsync(report, "stage_bio", BioColumns, BioRows(report, account), async pg =>
            {
                await OverwriteAsync(pg, "user_bio_changes", report);
                report.Inserted += await pg.InsertBioChangesAsync(_options.MatchWindow, _ct);
            });
    }

    private static readonly StageColumn[] AvatarColumns =
    [
        Text("user_id"), Time("at"), Text("image_url"), Text("thumbnail_image_url"), Text("previous_image_url"), Text("previous_thumbnail_image_url"),
        Text("avatar_name"), Text("avatar_owner_id"), Text("display_name"),
    ];

    private IEnumerable<object?[]> AvatarRows(TableReport report, LegacyAccount account) =>
        FeedRows(report, account.Table("feed_avatar"), ["owner_id", "avatar_name", "current_avatar_image_url", "current_avatar_thumbnail_image_url", "previous_current_avatar_image_url", "previous_current_avatar_thumbnail_image_url"],
            (r, userId, at) => [userId, at, r.Raw(5), r.Raw(6), r.Raw(7), r.Raw(8), r.Raw(4), r.Raw(3), r.String(2)]);

    /// <summary>feed_avatar -> user_avatar_changes; the avatar id is filled when the image belongs to a known avatar, as the server does.</summary>
    private async Task AvatarFeedAsync(LegacyAccount account)
    {
        var report = _report.Table(account.Table("feed_avatar"), "user_avatar_changes");
        await BulkAsync(report, "stage_avatar", AvatarColumns, AvatarRows(report, account), async pg =>
            {
                await OverwriteAsync(pg, "user_avatar_changes", report);
                report.Inserted += await pg.InsertAvatarChangesAsync(_options.MatchWindow, _ct);
            });
    }
}
