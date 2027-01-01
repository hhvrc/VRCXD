# Map: the original's database against the server's

Step 1 of `docs/db-compare-plan.md`. Read-only work: schema from `legacy/src/services/database/`
(`index.js`, `tableAlter.js`) and `legacy/src/services/config.js`, mapping from
`server/Common/Features/LegacyImport/`, model from `server/Common/VrcxDb/Models/`. No real data
was opened. Every claim below was checked against that code; line numbers are of the files as
they are now.

Short names for the code: `Feeds` = `LegacyImporter.Feeds.cs`, `GameLog` = `LegacyImporter.GameLog.cs`,
`Social` = `LegacyImporter.Social.cs`, `Local` = `LegacyImporter.Local.cs`, `Main` = `LegacyImporter.cs`,
`Refs` = `References.cs`, `Db` = `LegacyDatabase.cs`, `Store` = `server/Common/Services/Ingestion/VrchatStore.cs`.

## Summary

- The file holds **38 table kinds**: 19 global and 19 per account (the per-account ones carry the
  prefix `P_`, the user id without `-` and `_`, `Db.TablePrefix`, Db:173).
- **4 have no server home**: `cookies` and the three `P_activity_*_v2` tables. A fifth,
  `P_mutual_graph_friends`, has no table of its own but is represented by two others.
  `sqlite_*` internals are not counted as tables.
- **Not read at all** (only counted, `Main.SkippedTables`, Main:336-370): `cookies`,
  `P_activity_sessions_v2`, `P_activity_bucket_cache_v2`, `P_activity_sync_state_v2`,
  `sqlite_sequence`, `sqlite_stat1`, `sqlite_stat4`. `P_mutual_graph_friends` is read only to count.
  Any table the importer does not know is reported as "left out" (Main:365-366).
- The one file the importer never sees is the screenshot metadata cache
  (`legacy/Dotnet/ScreenshotMetadata`, its own database, a `cache` table). It is not
  `VRCX.sqlite3` and is out of scope.
- Server tables with no original counterpart (never a "file row" to compare): `sticker_spawns`,
  `game_log_clients`, `friend_log_hidden_entries`, `game_log_hidden_entries`, `custom_user_tags`,
  `player_moderations`, `favorites` (VRChat-side), `favorite_groups`, `groups` and group tables,
  `instances`, `worlds`, `avatars`, `users` (these three are also fed by caches), notification and status automation settings.

## Reading the tables

**Match** is what the importer treats as "the same row". It is the one definition the compare must
reuse (plan, "Rules this keeps").

**Differs** names columns whose value can legitimately differ between the two apps for one real
event. **Refilled** says whether the server overwrites that column from VRChat later, so an
overwrite from the file would be undone by the next sync.

**Cause tags** for "only in the file" rows:

| Tag | Meaning |
| --- | --- |
| D | Server down, so the pipeline event or the poll was not seen |
| A | Agent not connected (game log rows exist only through the agent) |
| P | VRChat pacing or refusal (friend list at 60 pages a minute, 15 minute back-off on 403/404, `Retry-After`, the 10 s per-friend limit) |
| R | A decision rule differs from the original (a bug, or a known divergence) |
| N | Not recorded by the server (no feature) |
| O | Written only in the original app by the owner (memos, favorites), so the server never had it |

"Only on the server" is tagged X (the original missed it, or its unique key collapsed it) or S
(a duplicate or stray row on our side).

Two facts that hold for every feed and game log table and shape the compare:

1. A row the server recorded itself leaves `display_name`, `world_name` and `group_name` null.
   Only imported rows carry them (model comments in `Users.cs`, e.g. `PresenceEvent` line 455-459).
   So "file has a name, server has null" is the normal state for a matched row, not a difference.
2. The original keeps one copy of each feed per account. The server stores one row per fact
   (`presence_events` and the change tables have no owner column). Two accounts that are both
   friends with someone have two file rows for one server row.

---

## Tier 1: `feed_gps`, `feed_online_offline` -> `presence_events`

### `P_feed_gps`

Columns: `id`, `created_at`, `user_id`, `display_name`, `location`, `world_name`,
`previous_location`, `time` (ms), `group_name` (`index.js` 69; `group_name` added by `tableAlter.js` 29).

Server: `presence_events` (kind `location`), Feeds:26, mapping at Feeds:41. `time` becomes
`duration_at_previous`; `location` also goes to `instance_location` (a stub instance is created).

Match (Feeds:84-95, predicate 90-94):

```
WHERE t.user_id = s.user_id AND t.at BETWEEN s.at - @w AND s.at + @w
  AND (t.kind = s.kind::presence_kind OR (s.kind = 'offline' AND t.kind = 'active'))
  AND (s.kind <> 'location' OR t.location IS NOT DISTINCT FROM s.location)
```

Natural key: (user, kind, location for `location`) within `MatchWindow`, default 120 s
(`LegacyImportOptions.MatchWindow`, Main:28). Inside the file only exact (user, at, kind) are folded
(`DISTINCT ON`, Feeds:86). The window is not one-to-one: one server row can absorb two file rows.

Can differ:

| Column | Why |
| --- | --- |
| `at` / `created_at` | Each app stamps when it noticed. The server uses its own `now` (`Store.ApplyPresenceAsync`, 469-; the original its own. Up to the window, more after a poll gap |
| `duration_at_previous` / `time` | Both measure from when they noticed the arrival; the server subtracts the traveling time (`Store` 505-512), the original may not |
| `previous_location` | The server blanks it for a first sighting (`PresenceChangedAt is null`) and uses `LocationBeforeTraveling` while traveling |
| `display_name`, `world_name`, `group_name` | Null on server rows (fact 1) |
| `traveling_to_location`, `platform` | Server only, no file column |

Refilled by VRChat: none. The table is append-only history.

Cause tags: D, P, R. (`P`: a friend seen only by the friend-list poll is stamped at the poll.
`R`: the "traveling" handling and `PresenceDebouncer` hold or merge events.)

### `P_feed_online_offline`

Columns: `id`, `created_at`, `user_id`, `display_name`, `type` (`Online`/`Offline`), `location`,
`world_name`, `time`, `group_name`; index on (`user_id`, `created_at`) (`index.js` 81-84).

Server: `presence_events` (kind `online` / `offline`), mapping Feeds:56 and 60. For `Offline`
the original's `location` is the place left, so it goes to `previous_location` and `location`
becomes `offline` (Feeds:60). Any other `type` is skipped (Feeds:62-63).

Match: the same statement as above (Feeds:84-95). `kind` must match, except that a file `offline`
also matches a server `active` (Feeds:93): the server has a kind the original does not (`active`,
signed in on the web or phone but not in game).

Can differ: as `feed_gps`, plus `time`: `Online` rows carry `duration = null` in the importer
(Feeds:56), the server stores the time on offline events.

Refilled: none.

Cause tags: D, P, R (`PresenceDebouncer` holds offline events, `holdOffline` in `Store.SyncFriendsAsync`).

---

## Tier 2: `feed_status`, `feed_bio`, `feed_avatar`

### `P_feed_status` -> `user_status_changes`

Columns: `id`, `created_at`, `user_id`, `display_name`, `status`, `status_description`,
`previous_status`, `previous_status_description` (`index.js` 72).

Match (Feeds:120-128, predicate 124-127): same user, `changed_at` within the window, same
`status`, and equal `status_description` after `coalesce(..., '')`.

Can differ: `changed_at`; `status_description` (the server stores it after
`VrchatText.StatusDescription`, the original's `sanitizeUserJson`, `Store` 324-336; an old
unsanitised file value will not equal it); `previous_status*` (each app's idea of the last value);
`display_name` (null on server rows).

Refilled by VRChat: no. But the server decides a change only against the stored user
(`Store.ApplyUserAsync` 324-336), and `users.status` and `users.status_description` are refilled
on every sync.

Cause tags: D, P (changes seen only on a friend-list poll or pipeline `user-update`), R (changes
to or from `offline` are ignored, as the original).

### `P_feed_bio` -> `user_bio_changes`

Columns: `id`, `created_at`, `user_id`, `display_name`, `bio`, `previous_bio`, `bio_links`
(JSON text), `previous_bio_links` (`index.js` 75; the links columns added by `tableAlter.js` 107).

Match (Feeds:141-149, predicate 145-148): same user, within the window, equal `bio` (null as
empty). The links are **not** compared.

Can differ: `changed_at`; `bio_links` and `previous_bio_links` (JSON text against `text[]`,
`StringArray` Main:293); `previous_bio`; `display_name`.

Refilled: the history rows no. `users.bio` and `users.bio_links` yes (`Store.ApplyProfileAsync`, and
`ProfileRefreshService`).

Cause tags: D, P (a bio is read only from `profile/{id}`; user payloads carry a blank one, `Store`
341-343, so a change is seen only when that user's profile is next fetched), R (the first bio seen
is never a change, `Store` 346).

### `P_feed_avatar` -> `user_avatar_changes`

Columns: `id`, `created_at`, `user_id`, `display_name`, `owner_id`, `avatar_name`,
`current_avatar_image_url`, `current_avatar_thumbnail_image_url`,
`previous_current_avatar_image_url`, `previous_current_avatar_thumbnail_image_url` (`index.js` 78).

Match (Feeds:163-173, predicate 169-172): same user, within the window, `image_url IS NOT DISTINCT FROM`.

Can differ: `changed_at`; `image_url` itself (the server compares the profile image VRChat shows,
banner or icon, `Store` 371-376; the original compares `currentAvatarImageUrl`; these are not always
the same URL, and then the match fails); `avatar_name`, `avatar_owner_id` (the server asks
`GET file/{id}`, the original did the same at its time; either may be null); `avatar_id` (server
resolves it by image, `Store` 392; the importer does the same, Feeds:167).

Refilled: history rows no; `users.current_avatar_*` and `users.icon_url` yes.

Cause tags: D, P (every row needs `GET file/{id}`, paced), R (the image comparison above; the robot
avatar is never recorded, `Store` 364-369).

---

## Tier 3: friend log

### `P_friend_log_current` -> `friendships` (open), `users` (stub names)

Columns: `user_id` (key), `display_name`, `trust_level`, `friend_number` (`index.js` 129).

Match: not row by row. Read into a dictionary (Social:55-64); every current friend without an open
interval becomes an open `FriendInterval` starting at `baseline` = first record minus 1 s
(Social:66-67, 140-145). It is then matched like the history rows below.

Can differ: `friend_number` (server assigns its own counter, `Store.SyncFriendsAsync` `++nextNumber`,
`Store` 1042; the importer overwrites it only when it adopts a friendship, Social:173); `trust_level`
(not stored by the server per friendship; it is `users.trust_level`).

Refilled: `users.trust_level` and `display_name` yes, on every friend sync.

Cause tags: D, P (a friendship is found by the friend list), R (friend numbers).

### `P_friend_log_history` -> four tables

Columns: `id`, `created_at`, `type` (`Friend`, `Unfriend`, `DisplayName`, `TrustLevel`,
`FriendRequest`, `CancelFriendRequest`, and the misspelling `CancelFriendRequst`), `user_id`,
`display_name`, `previous_display_name`, `trust_level`, `previous_trust_level`, `friend_number`
(`index.js` 132; `friend_number` added by `tableAlter.js` 55). Index on `user_id`.

The type decides the server table (Social:80-102):

| Type | Server table | Match |
| --- | --- | --- |
| `Friend` / `Unfriend` | `friendships` | Per (owner, friend): `same = mine.FirstOrDefault(f => f.StartedAt == i.Start)` (Social:159), an **exact** start time. An open file friendship with none of that start adopts a later server friendship and moves its `started_at` back (Social:166-177). An open one while the server has another open one is skipped (Social:178-182) |
| `FriendRequest` / `CancelFriendRequest` | `friend_request_events` | (owner, target, type, `created_at`) exact (Social:202) |
| `DisplayName` | `user_display_name_changes` | Per user: a file change that repeats the transition just before or after it (same previous and next names) is the same change. **No time window** (Social:240-248) |
| `TrustLevel` | `user_trust_changes` | The same, on (previous, next) trust level |

Can differ:

| Column | Why |
| --- | --- |
| `friendships.started_at` | The server uses its first sync time for friends it found at the start (`Store` 1042-1043); the original used the moment it noticed. Only exact equality or the adoption rule joins them |
| `friendships.ended_at` | Both take the moment of noticing |
| `friend_number` | Each app counts on its own |
| `display_name`, `ended_display_name` | Only imported rows have them (`Friendship` model, `Users.cs` 358-361) |
| `changed_at` of name and trust changes | The server stamps at the sync that noticed (`Store` 306-318); the original at its own. Not bounded by 120 s, which is why the importer matches by transition rather than by time |
| trust values | The server derives the level from tags (`TrustLevel.FromTags`); the original's label may differ for old rows (`tableFixes.cleanLegendFromFriendLog` deleted Veteran/Trusted flips) |

Refilled by VRChat: `friendships.ended_at` and `last_confirmed_at` yes (each friend sync);
`started_at`, `friend_number` no. The change tables no.

Cause tags: D, P (friend list paced), R (friend numbers, trust labels). `friend_request_events` is
recorded only for requests sent through VRCXD itself ("VRChat keeps no record of these", model
comment `Users.cs` 505), so a request made in the original's app is **N**, not a bug.

---

## Tier 4: game log (needs the agent)

### `gamelog_location` -> `stored_instance_visits` (the account's stays, source `game_log`)

Columns: `id`, `created_at`, `location`, `world_id`, `world_name`, `time` (ms), `group_name`,
`UNIQUE(created_at, location)` (`index.js` 168; `group_name` added by `tableAlter.js` 29).

Not per account: one game log for the PC. The importer gives each stay an owner account
(`AssignStayAccounts`, GameLog:115-151: the account whose own join line falls in the stay, else the
nearest known stay within a day, else the fallback account). **The owner is a guess**, so the
compare must say which account it assigned.

Server: `left_at = created_at + time`; `time = 0` ends where it began (GameLog:75, 168).
Non-instances (`local:`, `traveling`, offline) are skipped (GameLog:158-162).

Match (GameLog:273-289): `user_id`, `source = 'game_log'`, `instance_location` equal, `joined_at`
within 2 s. If the server's row is open (`left_at IS NULL`) it takes the file's leave time
(GameLog:273-279).

Can differ: `joined_at` (seconds, both read the same log line, but the original uses the time the
client wrote it); `left_at` (the server closes on the leave line or on the agent's disconnect, the
original on `time`); `world_name`, `group_name` (null on server rows); the owning account.

Refilled by VRChat: no.

Cause tags: A (main), R (stay owner, crash handling), N (`gamelog_location` rows for non-instance
locations are skipped by design), D (rarely: the agent resumes from `GameLogClient.LastEntryAt`,
so lines written while the server was down are replayed, not lost). Only on the server (X): the
original's `UNIQUE(created_at, location)` drops two stays in the same second.

### `gamelog_join_leave` -> `stored_instance_visits` (other players) and `unidentified_visits`

Columns: `id`, `created_at`, `type` (`OnPlayerJoined`/`OnPlayerLeft`), `display_name`, `location`,
`user_id`, `time`, `UNIQUE(created_at, type, display_name)` (`index.js` 177).

Joins and leaves are paired per (player, instance) (GameLog:209-238), a lone leave starts at
`created_at - time`, an open join ends with the stay. Paired visits go through the same match as
the stays (GameLog:273-289). A line with no user id is resolved by a display name that only one id
ever had (`ResolveName`, Main:184); the rest become `unidentified_visits`, matched on
(`display_name`, `instance_location`, `joined_at` within 2 s) (GameLog:250-253). The account's own
join and leave lines are dropped (GameLog:196-200).

Can differ: the pairing itself (the compare must pair file lines before it compares, the way the
importer does; a row "in the file" is a pair, not a line); `left_at`; `display_name` (null on
server rows for known users).

Refilled: no. The `users.display_name` is, but the visit row keeps its own.

Cause tags: A, R (pairing, 5 s tolerance `PairTolerance` GameLog:8), N (own join lines). X: the
unique key above drops two players joining in the same second with the same name.

### Not stored on the server's side from the original

`gamelog_join_leave` of the PC's own account is dropped by design (GameLog:196-200); its lines are
the stay.

---

## Tier 5: video plays, events, portal spawns, resource loads

### `gamelog_video_play` -> `video_plays`

Columns: `id`, `created_at`, `video_url`, `video_name`, `video_id`, `location`, `display_name`,
`user_id`, `UNIQUE(created_at, video_url)` (`index.js` 192).

Match (GameLog:323-328): unique index `(at, video_url)`, `ON CONFLICT DO NOTHING` (GameLog:327).
**Exact time**, no window. A one-second skew between the apps shows as one row only in each.

Can differ: `at`; `video_name` and `video_id` (the agent's parser and the YouTube API fill them);
`user_id` (the importer resolves it by name when missing, GameLog:311); server-only `video_pos`,
`video_length`.

Refilled: no.

Cause tags: A, R (agent parser), D rare. Match note: because the key is exact, an agent/original
time difference of 1 s turns every row into "only in the file" plus "only on the server". The compare
should report a near-match (same url, within 2 s) as its own class before calling it a gap.

### `gamelog_portal_spawn` -> `portal_spawns`

Columns: `id`, `created_at`, `display_name`, `location`, `user_id`, `instance_id`, `world_name`,
`UNIQUE(created_at, display_name)` (`index.js` 189).

Match (GameLog:354-363, predicate 358-362): same `instance_location` (null-safe), `at` within 2 s,
and the server's `display_name` null or equal.

Can differ: `at`; `user_id` (resolved by name, GameLog:343); `target_world_name`; `target_instance_location`.

Refilled: no.

Cause tags: A, R.

### `gamelog_resource_load` -> `resource_loads`

Columns: `id`, `created_at`, `resource_url`, `resource_type` (`ImageLoad`/`StringLoad`), `location`,
`UNIQUE(created_at, resource_url)` (`index.js` 195).

Match (GameLog:390-394): unique `(at, url)`, `ON CONFLICT DO NOTHING` (GameLog:393). Exact time.

Can differ: `at`; `kind` (mapped from the type, GameLog:378-383).

Refilled: no.

Cause tags: A, R, and **settings**: the server records them only when `AccountSettings.LogResourceLoad`
is on (`Local.cs` 118, the original's `VRCX_logResourceLoad`). A gap while it was off is **N**.

### `gamelog_event` -> `game_log_events` (kind `Event`)

Columns: `id`, `created_at`, `data`, `UNIQUE(created_at, data)` (`index.js` 198).

Match (GameLog:445): `at`, `kind` and `data` all equal (exact). The location is guessed from the stay
the PC was in (GameLog:410), since the original stored none.

Can differ: `at`; `instance_location` (guessed on import, set by the agent live).

Refilled: no.

Cause tags: A, R, N for the server-only kinds.

### `gamelog_external` -> `game_log_events` (kind `External`)

Columns: `id`, `created_at`, `message`, `display_name`, `user_id`, `location`,
`UNIQUE(created_at, message)` (`index.js` 201).

Match: the same statement as above, on (`at`, `kind`, `data = message`) (GameLog:441-446).
These lines come from other programs over the VRCX named pipe, so they depend on the agent running
the pipe (`docs/desktop-ipc.md`).

Cause tags: A, R. (If nothing sent the message to the agent's pipe, the server never had it: **N**.)

---

## Tier 6: notifications

### `P_notifications` (v1) -> `notifications` (version 1)

Columns: `id` (TEXT key), `created_at`, `type`, `sender_user_id`, `sender_username`,
`receiver_user_id`, `message`, `world_id`, `world_name`, `image_url`, `invite_message`,
`request_message`, `response_message`, `expired` (`index.js` 138).

Match (Social:276-283): `ON CONFLICT (owner_user_id, id) DO NOTHING`. Exact VRChat id. The
importer **never updates** a notification the server has (comment, Social:266: "keeps its own copy").

Server mapping: `details` JSON built from the flat columns (Social:297-301); `seen = true` always
(Social:302); `hidden = expired`.

Can differ:

| Column | Why |
| --- | --- |
| `seen` | The importer sets true for every v1 row; the server holds VRChat's flag, or what the owner did |
| `hidden` | File `expired`; server `Hidden` is set when VRChat no longer lists it |
| `message` | Server stores it after `VrchatText.ReplaceBioSymbols` (the original's sanitiser), `Store` 1119 |
| `details` | JSON object assembled by the importer against VRChat's own `details` |
| `created_at` | Same VRChat value in principle |
| `fetched_at` | Server bookkeeping; the importer sets it to `created_at` |

Refilled by VRChat: `message`, `details`, `seen`, `type`, `sender_username` yes, on every
notification sync (`Store.UpsertNotificationAsync`, 1114-1122) for notifications VRChat still holds;
`hidden` via the pipeline. A v1 notification VRChat has dropped is never refilled.

Cause tags: D (the pipeline notification is lost; the next login lists what VRChat still holds, so
only expired or old ones are gone), P (the notification list is paged and paced), R (the router's
rules, `NotificationDecider`, decide which are recorded; the original logged every kind).

### `P_notifications_v2` -> `notifications` (version 2)

Columns: `id`, `created_at`, `updated_at`, `expires_at`, `type`, `link`, `link_text`, `message`,
`title`, `image_url`, `seen`, `sender_user_id`, `sender_username`, `data`, `responses`, `details`
(`index.js` 141).

Match: the same insert (Social:276-283), the same exact key.

Can differ: `seen`, `responses` (JSON, may differ in key order or case), `details`, `updated_at`,
`expires_at`, `message`/`title` (sanitiser), `data` against server `details` (the importer puts `data`
in `details`, Social:319-320).

Refilled: all of them by VRChat while the notification is live (`UpsertNotificationAsync`, 1125-1139).

Cause tags: as v1.

---

## Tier 7: memos, notes, favorites, caches, moderation, the rest

All of these are matched on a real key. Row counts are small; the risk is the owner's own edits.

### `memos`, `world_memos`, `avatar_memos` -> `user_memos`, `world_memos`, `avatar_memos`

Columns: `user_id` (or `world_id`, `avatar_id`) key, `edited_at`, `memo` (`index.js` 222-229).

Match (Local:216-224): by id, `ON CONFLICT DO NOTHING`; the newer `edited_at` wins
(`WHERE t.updated_at < s.at`, Local:223). Memos are global in both apps, not per account.

Can differ: `memo`, `edited_at` (an edit made on only one side). Refilled: no.

Cause tags: O. (X when the owner typed it only on the server.)

### `P_notes` -> `user_notes`

Columns: `user_id` key, `display_name`, `note`, `created_at` (`index.js` 150).

Match (Social:377-382): (owner, target) only where none exists
(`WHERE NOT EXISTS ... owner_user_id = @owner AND target_user_id = s.target`, 380). The row id is
synthesised `legacy:{account}:{user}` (Social:371), so it differs from VRChat's `unote_` id.

Can differ: `note` (VRChat is the source of truth in both; the server sanitises it), `created_at`,
`id`.

Refilled by VRChat: **yes**, all of it. `SyncUserNotesAsync` rewrites `note`, `created_at`,
`target_user_id` by VRChat id, and a complete list deletes rows it no longer has (`Store` 1306-1324),
so a legacy row is replaced by VRChat's on the next notes sync. An overwrite here is the clearest
case of one the server would undo.

Cause tags: P (notes are paged), O.

### `favorite_friend`, `favorite_world`, `favorite_avatar` -> `local_favorites`, `local_favorite_groups`

Columns: `id`, `created_at`, `user_id` / `world_id` / `avatar_id`, `group_name` (`index.js` 210-219).

The originals are PC-wide, so the importer writes **one row per account** (Local:264).
Match (Local:269-273): (owner, type, `group_name`, target) by primary key,
`ON CONFLICT DO NOTHING`. Group names also from `config:VRCX_localFavoriteFriendsGroups`
(Local:250, 281-285), stored by (owner, type, name).

Can differ: `created_at`; the number of rows (file once, server once per account). Refilled: no
(these are local; VRChat-side favorites are the separate `favorites` table).

Cause tags: O.

### `favorite_print` -> `print_favorites`

Columns: `id`, `print_id` (unique), `created_at` (`index.js` 213). Match (Local:302-306):
(owner, `print_id`), one per account. Cause: O.

### `avatar_tags` -> `avatar_tags`

Columns: `avatar_id`, `tag`, `color`, primary key (`avatar_id`, `tag`) (`index.js` 231). Match
(Local:242-245): the primary key, `DO NOTHING`. `color` can differ and is never updated. Cause: O.

### `cache_avatar`, `cache_world` -> `avatars`, `worlds`

Columns: `id`, `added_at`, `author_id`, `author_name`, `created_at`, `description`, `image_url`,
`name`, `release_status`, `thumbnail_image_url`, `updated_at`, `version` (`index.js` 204-207).

Match: by id. A stub row is updated from the file (Local:165-171, `WHERE t.id = s.id AND t.is_stub`);
a row that is already filled is left (Local:178, `ON CONFLICT (id) DO NOTHING`).

Can differ: **every column**, because both are copies of what VRChat last returned and each app
fetched at another time: `name`, `description`, `image_url`, `thumbnail_image_url`, `release_status`,
`version`, `updated_at`, `author_name`. The server keeps more (`tags`, `capacity`, `visits`, ...) with no
file column.

Refilled by VRChat: **yes**, all of them (`Store.UpsertWorldAsync` 548, `UpsertAvatarAsync` 603,
`StubRefreshService` fills stubs). An overwrite would be undone by the next fetch of that world or avatar.
`added_at` maps to `first_seen_at` and `fetched_at` and is a bookkeeping field.

Cause tags: P (every world or avatar is a paced `GET`), N (the original also cached avatars seen in
the feed and favorites; the server fills them lazily), O.

### `P_moderation` -> `moderations_against`

Columns: `user_id` key, `updated_at`, `display_name`, `block`, `mute` (`index.js` 144). These are
people who blocked or muted the account (Photon), not the account's own moderations.

Match (Social:352-356): (owner, user) `DO NOTHING`. Can differ: `block`, `mute`, `updated_at`
(never updated). Refilled: no (the server's `player_moderations` is the other direction, from
VRChat).

Cause tags: A (Photon events come from the game), N if the agent does not forward them.

### `P_avatar_history` -> `avatar_usages`

Columns: `avatar_id` key, `created_at`, `time` (`index.js` 147). Match (Social:403-413):
(owner, avatar) `DO NOTHING`, then `last_used_at = GREATEST`, `time_spent = GREATEST` of the two.
`created_at` is the last wear; `time` ms.

Can differ: `last_used_at`, `time_spent` (each app only counts the time it watched, so the
importer takes the longer, not the sum). Refilled: no (`Store.RecordAvatarWearAsync` is the server's
own counter).

Cause tags: A (the wear time needs the game log), D, R.

### `P_mutual_graph_links`, `P_mutual_graph_meta`, `P_mutual_graph_friends` -> `mutual_friend_links`, `mutual_graph_meta`

Columns: links (`friend_id`, `mutual_id`), meta (`friend_id`, `last_fetched_at`, `opted_out`),
friends (`friend_id`) (`index.js` 153-159).

Match: links (owner, friend, mutual) `DO NOTHING` (Social:469); meta (owner, friend) `DO NOTHING`
(Social:479). `mutual_graph_friends` has no table: a friend in it with neither links nor meta "has
nothing more to store" (Social:483-491), so it is only counted.

Can differ: links (the set of mutuals of a friend at the time of the fetch), `last_fetched_at`.
Refilled: **yes**: the server replaces a friend's links on every fetch
(`MutualFriendLink` doc comment, `Social.cs` 223-226) and `last_fetched_at`.

Cause tags: P (5 a second, `VrchatRatePolicy.Upstream`), D.

### `P_user_profile` -> `users.bio`, `users.bio_links`, `users.profile_fetched_at`

Columns: `user_id` key, `bio`, `bio_links`, `updated_at` (`index.js` 162).

Match (Social:514-518): `UPDATE users ... WHERE u.id = s.user_id AND (u.profile_fetched_at IS NULL OR
u.profile_fetched_at < s.at)`. The file only wins where the server's profile fetch is older.

Can differ: `bio`, `bio_links`, `updated_at`. Refilled: **yes**, by the next profile fetch
(`Store.ApplyProfileAsync`, `ProfileRefreshService`). The server's value is the newer in nearly every case.

Cause tags: P.

### `configs` -> `legacy_settings` (+ `server_settings` `VRCX_id`, `accounts.settings`)

Columns: `key`, `value` (`config.js` 13).

Match (Local:334-340): the key, `DO NOTHING`, then an **update where the value differs**
(`UPDATE legacy_settings ... WHERE t.value <> s.value`, 338-340): this is the one table where the
importer already overwrites. `config:savedcredentials` is skipped (Local:311, 325-328).
`VRCX_id` is copied to `server_settings` only when none exists (Local:341-345).

Can differ: any value that the owner changed on one side. `accounts.settings` holds the settings
the server acts on; the importer fills them only for accounts it creates (Main:327), never for
existing ones.

Refilled: no. Cause tags: O.

---

## Not read, no server home

| Table | Columns | Server home | Why |
| --- | --- | --- | --- |
| `cookies` | `key`, `value` (`WebApi.cs` 152) | none | A login secret; the server keeps its own sessions (`Main` 354). The server keeps its own in `accounts.cookies` and `saved_credentials` |
| `P_activity_sessions_v2` | `session_id`, `user_id`, `start_at`, `end_at`, `is_open_tail`, `source_revision` | none | The Activity tab's cache, built by the original from `feed_online_offline` and `gamelog_location`; the server computes its own (`Main` 356) |
| `P_activity_bucket_cache_v2` | `user_id`, `target_user_id`, `range_days`, `view_kind`, `exclude_key`, `bucket_version`, `raw_buckets_json`, `normalized_buckets_json`, `built_from_cursor`, `summary_json`, `built_at` | none | A cache of the above, derived (`Main` 357) |
| `P_activity_sync_state_v2` | `user_id`, `updated_at`, `is_self`, `source_last_created_at`, `pending_session_start_at`, `cached_range_days` | none | Bookkeeping of that cache (`Main` 358) |
| `sqlite_sequence`, `sqlite_stat1`, `sqlite_stat4` | internal | none | SQLite internals (`Main` 355) |

The activity caches could be used to check the server's own activity numbers, but that is a different
compare (derived data against derived data) and not part of this plan.

---

## Per-table cause tags at a glance

| Original table | D | A | P | R | N | O |
| --- | --- | --- | --- | --- | --- | --- |
| `feed_gps` | x |  | x | x |  |  |
| `feed_online_offline` | x |  | x | x |  |  |
| `feed_status` | x |  | x | x |  |  |
| `feed_bio` | x |  | x | x |  |  |
| `feed_avatar` | x |  | x | x |  |  |
| `friend_log_current` | x |  | x | x |  |  |
| `friend_log_history` Friend/Unfriend | x |  | x | x |  |  |
| `friend_log_history` DisplayName/TrustLevel | x |  | x | x |  |  |
| `friend_log_history` FriendRequest | x |  |  |  | x |  |
| `gamelog_location` | rare | x |  | x | x |  |
| `gamelog_join_leave` | rare | x |  | x | x |  |
| `gamelog_video_play` | rare | x |  | x |  |  |
| `gamelog_portal_spawn` | rare | x |  | x |  |  |
| `gamelog_resource_load` | rare | x |  | x | x (setting off) |  |
| `gamelog_event` | rare | x |  | x |  |  |
| `gamelog_external` | rare | x |  | x | x (pipe not used) |  |
| `notifications`, `notifications_v2` | x |  | x | x |  |  |
| `memos`, `world_memos`, `avatar_memos` |  |  |  |  |  | x |
| `notes` |  |  | x |  |  | x |
| `favorite_*`, `favorite_print`, `avatar_tags` |  |  |  |  |  | x |
| `cache_avatar`, `cache_world` |  |  | x |  | x | x |
| `moderation` |  | x |  |  | x |  |
| `avatar_history` | x | x |  | x |  |  |
| `mutual_graph_*` | x |  | x |  |  |  |
| `user_profile` |  |  | x |  |  |  |
| `configs` |  |  |  |  |  | x |

---

## What the compare must do differently from the import

The import asks "is this file row already here". The compare also asks the other way, and counts.
These come from the code above and decide the diff engine's design.

1. **One-to-one pairing.** The import's `NOT EXISTS ... BETWEEN s.at - @w AND s.at + @w` lets one
   server row stand for several file rows. A real second event of the same kind within 120 s is
   dropped (Feeds:90-94). The compare must pair each file row with at most one server row (nearest in
   time first) and each server row with at most one file row, or "matched" counts are too high and
   real gaps hide.
2. **Fold the accounts first.** Feeds are per account in the file and global on the server (fact 2).
   Fold the file's copies of one event, by (user, kind, value, within the window), before comparing.
   The import does it implicitly, by running the accounts one after another, so the second account's row
   matches the first account's insert.
3. **Do not flag the enrichment columns.** `display_name`, `world_name`, `group_name` are null on
   server-recorded rows and filled on imported ones. Treat null against a value as "enriched",
   not "differs".
4. **Exact-key tables need a near class.** `video_plays`, `resource_loads` and `game_log_events`
   match on the exact timestamp. Report "same key, time within 2 s" as its own class.
5. **Friendships match by state, not by time.** Use (owner, friend) and whether the friendship is open
   or closed, with the start time only as a reported difference. The server's start time is its
   first sync for a friend it found at that point.
6. **Name and trust changes match by transition** (previous, next), with the time as a reported
   difference. The time window of the feeds does not apply (Social:240-248).
7. **Game log stays need the guessed owner.** Report which account the importer assigned
   (`AssignStayAccounts`), and the three ways it was chosen (the importer already counts them,
   GameLog:150).
8. **Rows the importer skips are a fourth class**, "ignored by rule", not "only in the file":
   rows with no `created_at` or `user_id`, non-instances, the PC's own join lines, unknown types.
   `TableReport.Skip` already counts them with a reason.
9. **Local favorites and print favorites are fanned out per account** on import; the compare expands
   the file the same way.
10. **Match the same names the import uses**, including `ResolveName` (Main:184) for lines that carry
    only a display name.
11. **Time stamps.** `LegacyTime.Parse` (Db:224-232) accepts the original's ISO text or milliseconds
    and takes anything else as UTC; the clock offset the plan measures is on top of that.

---

## Proposal: an uptime marker (for step 2)

Needed because nothing records when the server or the agent was down. What exists now:

- `game_log_clients.last_seen_at` and `last_entry_at` (`Social.cs` 189-207): the latest agent
  connection only, no history. The heartbeat and current instance of a client are in Redis
  (`RedisStateStores.cs` 171), gone when Redis is.
- Nothing for the server itself.

So a gap in the server's rows cannot be told from a bug. The marker is a table the server writes
while it runs. From the day it is deployed, the compare can tag **D** with evidence.

### Table `server_runs`

One row per process start.

| Column | Type | Meaning |
| --- | --- | --- |
| `id` | `bigint` identity | Key |
| `started_at` | `timestamptz` not null | When the process started |
| `last_heartbeat_at` | `timestamptz` not null | Updated by the heartbeat; equal to `started_at` at the start |
| `stopped_at` | `timestamptz` null | Set on a clean shutdown; null while running or after a crash |
| `version` | `text` null | The server's version, to tell a restart for an update |
| `instance_id` | `text` null | Host name or a random id, so two instances (the single-instance guard should prevent it, `SingleInstanceGuard.cs`) are visible |

Index: `started_at`. No foreign keys.

### The writer

A `BackgroundService` in `server/API/Services/` (next to `PipelineService`), one `INSERT` at start and
`UPDATE server_runs SET last_heartbeat_at = now()` every 30 seconds, and `stopped_at` on
`StopAsync`. At start, a row with no `stopped_at` is a crash: `stopped_at` stays null (the real stop is unknown)
and `last_heartbeat_at` is used as its end. Prune rows older than
400 days weekly. Cost: one single-row update per 30 s, no VRChat call, no per-item SQL.

Downtime between two runs is `next.started_at - (prev.stopped_at ?? prev.last_heartbeat_at)`.
The error is at most one heartbeat (30 s). A gap shorter than 30 s is not reported; the compare
rounds up to its window anyway.

### The reader

A small query in a feature folder (`Features/Database/`, which already exists) that returns the
down intervals in a range. The compare tags a "only in the file" row **D** when its time falls inside one
(or within the match window of one). Before the first row it says "not recorded", never "up".

### Migration

Per the skill `add-ef-migration`:

1. Add `ServerRun` to `server/Common/VrcxDb/Models/` and a `DbSet<ServerRun>`.
2. Map it in `VrcxContext.OnModelCreating` (`ToTable("server_runs")`, key, index).
3. `dotnet ef migrations add ServerRuns` (project `Common`, startup `MigrationHelper`, context
   `MigrationVrcxContext`). It creates one table and one index; nothing in existing tables changes.
4. CI's `has-pending-model-changes` check passes only when the generated files are committed.
5. Tests: a `Common.Tests` case for the interval maths (crash, clean stop, overlap, first run) and one
   integration test that two runs give one gap.

### Optional second table, only with the owner's OK

`agent_sessions` (`client_id`, `connected_at`, `last_heartbeat_at`, `disconnected_at`), written by
the agent websocket handler (`LiveSocketHandler`). It gives **A** the same evidence. Without it, A is
inferred: a game log gap with no row in the file's neighbouring period for any account. Not part of
what the owner asked for; listed so the decision is explicit.

### Limits

- It says nothing about before it ships. The first compare after deployment starts at the first
  `server_runs.started_at`; earlier gaps stay "unknown".
- It says the process was up, not that VRChat or the pipeline worked. A pipeline outage with the
  server up is still not recorded (tag P by the logs, or not at all).
