# LegacyImport

Carries an original VRCX database (`%APPDATA%\VRCX\VRCX.sqlite3`) into this server's database, or
compares the two. The importer is `Common/Features/LegacyImport/`; there are two ways to run it:

| | PostgreSQL server | [Local mode](../../docs/local.md) (SQLite) |
| --- | --- | --- |
| Settings page | Yes | Yes |
| Command line tool | Yes | No |

## From the Settings page

Settings, Advanced, Import from VRCX. Pick the file, and the page uploads it to the server in
parts of 16 MiB: the files are often larger than 700 MB, and a proxy in front of the server
(Cloudflare's refuses bodies over 100 MB) need not take it in one piece. Check runs a dry run
and shows what the file holds. Compare with this server shows, per table, what matches, differs or
is only on one side, and where it is safe lets you skip a table or overwrite chosen fields. Either
one unlocks Import, which brings the file in. The import uses only this server's database, makes no
VRChat call, and takes about a minute on a large file with Postgres. The file waits in
`VRCX__LEGACYIMPORT__DIR` (`imports` in the profile in local mode) and is deleted once it has been
imported. Close VRCX before picking the file: while it runs, its
latest writes are in `VRCX.sqlite3-wal` beside it, and only `VRCX.sqlite3` is uploaded.

The endpoints, under the API token like everything else:

| Request | Does |
| --- | --- |
| `GET /1/legacy-import` | The upload, the step running and the last report. The page follows the same status on the live socket's `legacy_import` topic (`docs/live-topics.md`) |
| `POST /1/legacy-import` `{"size": n}` | Starts an upload, replacing the last one |
| `PUT /1/legacy-import/{uploadId}?offset=n` | One part as the raw body, at most 64 MiB, starting where the file ends. A 409 says where that is |
| `POST /1/legacy-import/{uploadId}/dry-run` | Accepts the same optional choices as import and previews the selected tables in the background |
| `POST /1/legacy-import/{uploadId}/compare` | Compares the file with this server in the background and writes nothing |
| `GET /1/legacy-import/comparison`, `/comparison.md` | The last comparison as JSON or Markdown. Both hold real names and ids |
| `POST /1/legacy-import/{uploadId}/import` | Imports in the background and deletes the file |
| `...?replaceHistory=true` on the dry run or the import | First deletes this server's history of the kinds the file holds; see below. The check only lists what would go |
| `DELETE /1/legacy-import` | Forgets the upload and deletes the file |

## From the command line

The tool works with a PostgreSQL server only. For a local profile use the Settings page.

On the PC that holds the file. A console tool reads it in place, even while VRCX runs, and needs
only a Postgres connection to wherever the server's database is. The server has to have started
once against that database, so its migrations are applied. The tool checks this and stops if
they are not.

```
cd server
dotnet run --project LegacyImport -- --dry-run
dotnet run --project LegacyImport -- --connection "Host=...;Database=vrcx;Username=...;Password=..."
```

| Option | Meaning |
| --- | --- |
| `--sqlite PATH` | The file. Defaults to `%APPDATA%\VRCX\VRCX.sqlite3`. |
| `--compare` | Compare the file's feeds, history and saved state with what this server holds and print, per table, how many rows match, differ in a field, or are only on one side, the window compared and the clock offset between the two apps. Writes nothing; needs Postgres. Rows are paired one to one by user, kind and time within `--match-window-seconds`. Remaining bio changes can match by identical before and after text and links. Status and avatar changes can also match by identical transition within one hour. File-only samples prioritize times when the server was running. These pairs do not contribute to the clock offset or change overwrite behavior. The window runs from the server's first row to ten minutes before the older of the two newest rows. Avatar usage and tags, mutual graph links and metadata, the latest user profiles and imported settings are compared by key without a time window. These checks offer no overwrite. Settings report equality only and skip saved credentials. |
| `--report-dir DIR` | With `--compare`, also write `compare.json` (every number and kept sample) and `compare.md` (summary and samples) there. They hold real names and ids; use `import-reports/` at the repository root, which git ignores. |
| `--skip-table NAME` | Leave a table alone whatever the file holds. Use the comparison target name, including qualifiers like `stored_instance_visits (source game_log)`. Skipped targets are also excluded from replacement. |
| `--overwrite-table NAME:COLS` | Replace this server's value with the file's in the named comma-separated columns, where both hold a value and they differ (for example `user_status_changes:status_description`). Off unless given, never for every column, and the old values are printed so they can be put back; back the database up first. Columns the server refills from VRChat (names) will be changed back by the next sync. Not for `duration` or `bio_links`. |
| `--dry-run` | Read the file only and print what would be imported. Postgres is not contacted. |
| `--replace-history` | First delete this server's history of the kinds the file holds; see below. |
| `--connection CONN` | Npgsql connection string. `VRCX__DB__CONN` works as well. |
| `--game-log-account ID` | Owner of game log stays that the log cannot attribute. Defaults to the account with most stays. |
| `--match-window-seconds N` | How close a feed row and one this server recorded must be to count as the same event. Defaults to 120. |

When several avatar switches fit the match window, comparison and overwrite pair identical
previous and current images first, then pair the remaining rows by time. A zero friend number
in VRCX means unknown and cannot replace a server number. The friend log treats multiple
friendships starting at an account's earliest timestamp as its initial list. Comparison still
checks matching file entries but omits unmatched server starts from that initial list.

The JSON and Markdown downloads include a separate live comparison (`liveComparisons`) for
notifications, presence, status, bio and avatar changes. VRCX has no run log. The estimate covers recorded
server uptime within the match tolerance of any VRCX friend feed observation across the
accounts in the file. Quiet periods are excluded, and the last ten minutes of observations
are left to settle. Without usable overlap the live list is empty and the report explains why.
The live presence counts follow the feed's transition rules. The history comparison keeps
the raw rows for import review. Both show counts by presence kind. Samples prioritize distinct users
and draw from the full time range, filling spare slots with additional events.

Both reports break notifications down by type. They omit the v1 events VRCX leaves out
of SQLite (friend requests, ignored requests, dotted types and self-sent messages).
VRChat IDs pair within an account. Local group changes instead pair once by group and
normalized message within the match tolerance. An inferred match cannot overwrite a row.
The comparison accounts for VRChat punctuation and the emoji name VRCX adds to a boop.
The live estimate uses friend feed activity, since a notification can arrive long after
its creation time.

How the tool treats the source file and the database:

- **The source file is never written.** SQLite opens it with `Mode=ReadOnly` and `PRAGMA query_only`, inside one read transaction. That works while VRCX has the file open and is writing to it, and the whole import sees one consistent snapshot.
- **Each table is its own transaction.** Local mode uses a prepared statement to fill a temporary SQLite table. Comparisons roll back the temporary data and leave the main database available to writers. On PostgreSQL rows go in by binary `COPY` into a temporary staging table, then set-based `INSERT ... SELECT` statements add the rows that are missing. No row costs a round trip of its own.
- **Safe to run again or resume.** Rows already present are matched by their natural key, so a run that failed halfway is simply run again.
- **Speed.** A dry run over a 776 MB file takes about 20 seconds.

## Coexisting with what this server recorded

The original and this server may both have watched the same things.

- **Game log visits.** A stay (or a player's visit) with the same user, instance, `game_log` source and a join time within 2 seconds is the same row. If this server's copy was left open, it takes the original's leave time. For the account's own completed stays only, a later server join also matches if it is at most 30 seconds late, the server leave is at most 10 seconds earlier, and each side has just one candidate. The server keeps its recorded times.
- **Feed rows.** A presence event, status, bio or avatar change for the same user and the same value within the match window is the same event.
- **Friendships.** Friend sync records a friendship as starting at this server's first sync. If the original knew of it earlier, it now starts then, and it takes the original's friend number. Overlapping friendships with nearby end times are matched once per person. If the file shows an unfriend and a later friendship inside an open interval, the import splits that interval.
- **Everything else** has a real key: notification ids, avatar and world ids, (owner, target) pairs, and (at, url) for video plays and resource loads.

### Replacing this server's history

What the two apps logged as they watched has no key, and two apps log the same moment differently:
seconds apart, or not at all when one missed it. The match above can then keep both copies. The
switch "Replace this server's history" on the Settings page (or `--replace-history`) first deletes
this server's rows of those kinds, each between its first and last timestamps in the file, so the file's
copy is the only one:

| Deleted here | Time range taken from |
| --- | --- |
| `presence_events` | `P_feed_gps`, `P_feed_online_offline` (every account) |
| `user_status_changes`, `user_bio_changes`, `user_avatar_changes` | `P_feed_status`, `P_feed_bio`, `P_feed_avatar` |
| `user_display_name_changes`, `user_trust_changes` | `P_friend_log_history` |
| `friend_request_events` of each account in the file | that account's `P_friend_log_history` |
| `stored_instance_visits` with source `game_log`, `unidentified_visits` | `gamelog_location`, `gamelog_join_leave` |
| `video_plays`, `portal_spawns`, `resource_loads` | `gamelog_video_play`, `gamelog_portal_spawn`, `gamelog_resource_load` |
| `game_log_events` of kind `Event` and `External` | `gamelog_event`, `gamelog_external` |

Older and newer rows stay. Friend feed and profile history is limited to people represented
in the corresponding source tables. Game log rows in the selected period can belong to any PC.
Use Skip to exclude a target from both replacement and import. Friendships,
notifications, memos, notes, favorites and everything else with a real key are not touched, and
neither are the visits this server saw over the pipeline. The deletes run in one transaction
before the import; the report's notes say how many rows of each went. Off by default.

## Mapping

Types are the Postgres ones. Local mode stores arrays and JSON as text (`server/README.md`, Local mode).

`P_` is an account's table prefix (its user id without `-` and `_`).

| Original | Here | Notes |
| --- | --- | --- |
| `P_*` prefixes | `accounts` | An account not yet here is created with `session_valid = false`, so it is waiting for a login. Its settings come from `configs`. |
| `gamelog_location` | `stored_instance_visits` (the account, source `game_log`) | `left_at = created_at + time`. A stay whose time is 0 was never closed (a crash) and ends where it began. `world_name` and `group_name` are kept. The owner is the account whose own join line falls in the stay, else the nearest such stay within a day, else the fallback account. Non-instances (`local:`, `traveling`, offline) are skipped. |
| `gamelog_join_leave` | `stored_instance_visits` (other players, `game_log`), `unidentified_visits` | Join and leave lines are paired per player and instance. A lone leave starts at `created_at - time`. A lone join ends with the stay. Old lines without a user id are resolved by a display name that only one user id ever had; the rest go to `unidentified_visits` (name, instance, joined, left). The PC's own lines are the stay itself. |
| `gamelog_video_play` | `video_plays` | The user id is resolved by name when missing. |
| `gamelog_portal_spawn` | `portal_spawns` | `instance_id` and `world_name` become the target. |
| `gamelog_resource_load` | `resource_loads` | `ImageLoad`/`StringLoad` map to `image`/`string`. |
| `gamelog_event` | `game_log_events` (kind `Event`) | The location is the stay the PC was in. |
| `gamelog_external` | `game_log_events` (kind `External`) | |
| `P_feed_gps` | `presence_events` (kind `location`) | `time` becomes `duration_at_previous`. `display_name`, `world_name` and `group_name` are kept. |
| `P_feed_online_offline` | `presence_events` (kind `online` / `offline`) | Offline leaves `location` (kept as `previous_location`) after `time`. |
| `P_feed_status` | `user_status_changes` | |
| `P_feed_bio` | `user_bio_changes` | `bio_links` JSON becomes `text[]`. |
| `P_feed_avatar` | `user_avatar_changes` | `avatar_id` is filled when the image is a known avatar's. |
| `P_friend_log_current`, `P_friend_log_history` Friend/Unfriend | `friendships` | Friend opens a friendship and Unfriend ends it. Friends from before logging began start just before the account's first record, which the friend log treats as the starting point. `display_name` and `ended_display_name` are kept. |
| `P_friend_log_history` DisplayName / TrustLevel | `user_display_name_changes`, `user_trust_changes` | Stored once per user. The copies other accounts logged of the same change are dropped. |
| `P_friend_log_history` FriendRequest / CancelFriendRequest | `friend_request_events` | |
| `P_notifications` | `notifications` (version 1) | The world, image and message columns become `details`. `expired` becomes `hidden`. Seen. |
| `P_notifications_v2` | `notifications` (version 2) | `data` goes to `details`, `responses` to `responses`, and `details` to `v2_details`. |
| `P_moderation` | `moderations_against` | Users who blocked or muted the account (Photon). These are not the account's own moderations. |
| `P_notes` | `user_notes` | Only where there is no note for the pair. The next notes sync replaces it with VRChat's own. |
| `P_avatar_history` | `avatar_usages` | The later use and the longer time win. |
| `P_mutual_graph_links`, `P_mutual_graph_meta` | `mutual_friend_links`, `mutual_graph_meta` | |
| `P_mutual_graph_friends` | (in links / meta) | A fetched friend with neither links nor meta has nothing more to store. |
| `P_user_profile` | `users.bio`, `bio_links`, `profile_fetched_at` | Only where newer. |
| `cache_avatar`, `cache_world` | `avatars`, `worlds` | Inserted, or filling a stub. |
| `memos`, `world_memos`, `avatar_memos` | `user_memos`, `world_memos`, `avatar_memos` | The newer edit wins. |
| `avatar_tags` | `avatar_tags` | |
| `favorite_friend` / `_world` / `_avatar` | `local_favorites`, `local_favorite_groups` | These were PC-wide, so every account gets them. Friend groups also come from `config:vrcx_localfavoritefriendsgroups`. |
| `favorite_print` | `print_favorites` | Every account gets them. |
| `configs` | `legacy_settings` | Every key verbatim. `VRCX_id` becomes `server_settings` `VRCX_id` when there is none. The settings this server acts on are applied to the accounts it creates. |

Every user, world, group, avatar and instance referenced is created as a stub when it is not
already known, named after the latest name the file has for it.

## Not imported

- **`cookies` and `config:savedcredentials`.** These are VRChat logins and session cookies: secrets. This server keeps its own sessions.
- **`P_activity_*_v2`.** The original's Activity tab cache, built from `feed_online_offline` and `gamelog_location`. Both are imported, and this server computes the cache from them.
- **`sqlite_*`.** SQLite's internal tables.
