namespace VRCX.Common.Features.LegacyImport;

public sealed partial class LegacyImporter
{
    // These snapshots have their own merge rules. Compare by identity and leave
    // those rules in charge on import, without offering a column overwrite.
    private async Task CompareStoredStateAsync()
    {
        Task Check(string source, string target, StageColumn[] columns, IEnumerable<object?[]> rows,
            string file, string server, params string[] fields) =>
            CompareOneAsync(columns, rows, new CompareSpec(source, target, file, server,
                fields.Select(name => new CompareColumn(name, Overwritable: false)).ToArray(),
                PairWindow: Always, Choosable: false, Stage: "stage_snapshot", Windowed: false));

        await Check("avatar_history", "avatar_usages",
            [Text("owner"), Text("avatar_id"), Time("at"), Interval("duration")],
            ForEachAccount("avatar_history", (report, account) =>
                WearRows(report, account).Select(r => new object?[] { account.UserId, r[0], r[1], r[2] })),
            """
            SELECT owner, avatar_id, at, NULL::text, NULL::text,
                (extract(epoch FROM at)*1000)::bigint::text, (extract(epoch FROM duration)*1000)::bigint::text
            FROM stage_snapshot
            """,
            """
            SELECT owner_user_id, avatar_id, last_used_at, NULL::text, NULL::text,
                (extract(epoch FROM last_used_at)*1000)::bigint::text, (extract(epoch FROM time_spent)*1000)::bigint::text
            FROM avatar_usages
            """, "last_used_at", "time_spent");

        await Check("avatar_tags", "avatar_tags", [Text("avatar_id"), Text("tag"), Text("color")],
            TagRows(_report.Table("avatar_tags", "(compared)")),
            "SELECT avatar_id, tag, timestamptz 'epoch', NULL::text, NULL::text, coalesce(color, '') FROM stage_snapshot",
            "SELECT avatar_id, tag, timestamptz 'epoch', NULL::text, NULL::text, coalesce(color, '') FROM avatar_tags", "color");

        await Check("mutual_graph_links", "mutual_friend_links", [Text("owner"), Text("friend_id"), Text("mutual_id")],
            ForEachAccount("mutual_graph_links", (report, account) =>
                GraphLinks(report, account).Select(link => new object?[] { account.UserId, link.Friend, link.Mutual })),
            "SELECT owner, friend_id || chr(31) || mutual_id, timestamptz 'epoch', NULL::text, NULL::text FROM stage_snapshot",
            "SELECT owner_user_id, friend_user_id || chr(31) || mutual_user_id, timestamptz 'epoch', NULL::text, NULL::text FROM mutual_friend_links");

        await Check("mutual_graph_meta", "mutual_graph_meta", [Text("owner"), Text("friend_id"), Time("at"), Bool("opted_out")],
            ForEachAccount("mutual_graph_meta", (report, account) =>
                GraphMeta(report, account).Select(pair => new object?[] { account.UserId, pair.Key, pair.Value.At, pair.Value.OptedOut })),
            "SELECT owner, friend_id, at, NULL::text, NULL::text, opted_out::text, (extract(epoch FROM at)*1000)::bigint::text FROM stage_snapshot",
            "SELECT owner_user_id, friend_user_id, last_fetched_at, NULL::text, NULL::text, opted_out::text, (extract(epoch FROM last_fetched_at)*1000)::bigint::text FROM mutual_graph_meta",
            "opted_out", "last_fetched_at");

        // VRCX keeps a copy per account. The server shares the most recent profile.
        await Check("user_profile", "users (profile)", [Text("user_id"), Text("bio"), TextArray("bio_links"), Time("at")],
            ForEachAccount("user_profile", ProfileRows),
            """
            SELECT '', user_id, at, NULL::text, NULL::text, bio, to_json(bio_links)::text
            FROM (SELECT DISTINCT ON (user_id) * FROM stage_snapshot ORDER BY user_id, at DESC) f
            """,
            "SELECT '', id, profile_fetched_at, NULL::text, NULL::text, bio, to_json(bio_links)::text FROM users WHERE profile_fetched_at IS NOT NULL",
            "bio", "bio_links");

        // Settings may contain webhook URLs and tokens. Only equality leaves Postgres.
        await Check("configs", "legacy_settings", [Text("key"), Text("value")],
            ConfigRows(_report.Table("configs", "(compared)")),
            """
            SELECT '', f.key, timestamptz 'epoch', NULL::text, NULL::text,
                CASE WHEN f.value IS DISTINCT FROM s.value THEN 'different' ELSE 'same' END
            FROM stage_snapshot f LEFT JOIN legacy_settings s USING (key)
            """,
            "SELECT '', key, timestamptz 'epoch', NULL::text, NULL::text, 'same'::text FROM legacy_settings WHERE lower(key) <> 'config:savedcredentials'",
            "value");
    }
}
