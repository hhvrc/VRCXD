# Comparing the original's database with VRCXD's, inside the import

Goal: when the server already holds data, an import of the original's database must not run
blind. It shows what differs, per table, and the owner chooses what to do. The same report is
how we find gaps in VRCXD's own recording: run both apps side by side, import-check the file, and
trace each "only in the original" row to a bug or a missing feature. The owner decided this shape
(a review step in the import, on the Settings page and the command line, with an exported
report) and its options.

## Status

Built, for the four friend feed tables (`presence_events`, `user_status_changes`,
`user_bio_changes`, `user_avatar_changes`):

- `server_runs` (migration `ServerRuns`) records when the server ran; the check reads it to tell a
  row the server could not have recorded from one it missed (`ServerUptime`).
- The diff engine (`TableComparer`, `LegacyImporter.Compare.cs`): one-to-one pairing, the window,
  the clock offset, folded per-account copies, null versus value not a difference.
- The report as JSON and Markdown (`ComparisonReport`; `--report-dir` on the console tool, a
  download on the Settings page). `import-reports/` is git-ignored.
- The Settings review with per-table choices (add what is missing, skip, guarded overwrite), the
  endpoints `POST .../compare`, `GET /1/legacy-import/comparison[.md]` and the import body, and the
  console tool's `--compare`, `--skip-table`, `--overwrite-table NAME:COLS`. The import refuses an
  unconfirmed overwrite before it starts and returns every replaced value with its old one.

The import review also compares these tables.

- Table 3, the friend log: name and trust changes (paired by the transition, however far apart the
  two apps noticed it), friend requests and friendship starts and ends (the same only at the same
  second), friend numbers when they differ.
- Table 4, the game log: the visits the import would write (the PC's own stays and other players
  paired from their join and leave lines, by `ReadGameLog`, `StayRows` and `PlayerRows`, shared with
  the import) against `stored_instance_visits` of source `game_log`, by user, instance and join time
  within two seconds. For the account's own closed stays, both compare and import also pair a unique
  server stay starting up to 30 seconds later and ending up to 10 seconds earlier. Leave times still
  compare within two seconds. Compare the players the
  log names only by display name against `unidentified_visits`.

- Table 5, the parsers' rows: video plays, portal spawns, resource loads and the event and external
  lines, each one to one with its table by time (two seconds) and what it names (the video, the
  portal's owner, the url, the line's text). The import's row builders for them are shared too.

- Table 6, notifications: v1 and v2 paired by id whatever the gap in time, comparing type, sender and message.

- Table 7, state kept as it is: user, world and avatar memos, notes, moderations, local favorites with
  their groups and prints, and the avatar and world caches. They are compared by id and not by time
  (a spec with no window), and the caches only show differences, since every column is one VRChat refills.
- Choices for every table above: skip, and overwrite of the compared columns. One guarded overwrite serves all;
  a column names the cast that turns its compared text back into its type, so `duration`, `bio_links`
  and a leave time are overwritable too.

## Reading the comparison after a side-by-side run

Use **Estimated live overlap** for feed recording. It uses the server's uptime and the
original's nearby feed observations. A change discovered during a quiet period can fall
outside that overlap. Use **Import history** to check for it before calling it missing.
When the sample limit is reached, file-only rows during known server uptime come first.

- A destination update with the same location on both sides is not a GPS move. The live
  feed and live comparison omit it. Import history still shows the stored row.
- For a duration difference, subtract each duration from the event time and check the
  preceding online or location event. The original can start its clock when it first sees
  a friend after startup. The server can have an earlier, continuous record of that stay.
- The normal time pairing runs first. Identical status or avatar transitions can then
  pair once within an hour, and identical bio transitions across the comparison window.
  These extra matches never determine a clock offset or an overwrite.
- For the account's own visits, check the game's Joining line. A VRChat location event
  can start a fallback stay before the PC reconnects. A PC join up to 30 seconds earlier
  can correct that open stay. Import and comparison still use the two-second tolerance.
- A previous report cannot show the effect of a recording fix. Compare a new snapshot
  after both apps have recorded the same period, and keep the original history intact.

## What exists

`server/Common/Features/LegacyImport/` reads `VRCX.sqlite3` read-only and already holds, per
table, the natural keys and match windows (a game log stay within 2 seconds of the join, a feed
row within 120 seconds, the rest by real keys; see `server/LegacyImport/README.md`). The dry run
(`POST .../dry-run`, `--dry-run`) reads the file and reports what an import would add. The
import runs in the background and reports per table. The review extends the dry run, so "same
row" keeps meaning what the import means.

## The flow

1. **Check** (the existing dry run, now with Postgres read as well). For each table the report
   gives four classes: matched, only in the file, only on the server, and matched with a field
   that differs (the fields named, old and new value).
2. **Review.** The Settings page shows a table of counts per table and class, and opens a table to
   show samples. Nothing is written until the owner picks.
3. **Choose, per table:**
   - **Add what is missing.** The default and today's behaviour. Rows the server has are left
     alone.
   - **Skip the table.** Leave it alone, whatever the file holds.
   - **Replace this server's history** for the kinds that have no key (today's switch; it stays
     as it is, with its own list of what goes).
   - **Overwrite fields that differ.** Off by default, per table, and guarded (see below).
4. **Import** acts on exactly the choices, and its report says what it did, per table.
5. **Export the report** at either step: JSON (every differing row, for tools) and Markdown (the
   summary and samples, to read or to hand to me). Both are downloads. They hold real names and
   ids, so they are never written into the repo; the command line writes them to a git-ignored
   folder.

## Guards on "overwrite fields that differ"

It can undo something the owner changed on the server since, so it is made hard to do by
accident:

- It is off until the owner opens a table's differences and switches it on for that table. There
  is no "overwrite everything" control.
- The page shows, in place, a warning in plain words: what it replaces, that the server's value
  is lost, and that it cannot be undone except from a backup. It shows the count and the first
  rows with the server's value next to the file's value.
- Matched fields are listed per column, and the owner picks the columns. A column the server
  fills from VRChat (names, avatar names) is marked, since the next sync can change it back.
- The owner types the table's name to confirm, and the import refuses to overwrite without that
  confirmation in the request (the command line needs `--overwrite-table <name>` with the table
  named, never a bare flag).
- Each overwritten row is logged in the report with the old value, so it can be put back.

## Finding VRCXD's gaps

Run both apps over the same period, then the check:

- **The window.** From the first row VRCXD recorded to the older of the two newest rows minus 10
  minutes, so a row still being written is not "missing". Both ends can be overridden.
- **The clock.** The apps stamp the same moment seconds apart. The check reports the median
  difference over rows that match unambiguously; a large offset is a finding.
- **Causes.** Each "only in the file" row is tagged with what VRCXD was doing then: the server
  was down, the agent was not connected (game log rows need it), VRChat refused or paced a
  request, a decision rule differs from the original (a bug), or VRCXD does not record that kind
  at all (a missing feature). "Only on the server" is split into the original missed it (not
  ours) and a duplicate or stray row (ours).

## Tables, in order of value

| Order | Original table | VRCXD table | Why |
| --- | --- | --- | --- |
| 1 | `feed_gps`, `feed_online_offline` | `presence_events` | Most rows, clearest rule (pipeline events) |
| 2 | `feed_status`, `feed_bio`, `feed_avatar` | `user_status_changes`, `user_bio_changes`, `user_avatar_changes` | Same source, simple |
| 3 | friend log: history, display names, trust | `friendships`, `user_display_name_changes`, `user_trust_changes`, `friend_request_events` | Friend sync rules |
| 4 | `gamelog_location`, `gamelog_join_leave` | `stored_instance_visits` (source `game_log`), `unidentified_visits` | Needs the agent; most likely to differ |
| 5 | video plays, events, portal spawns, resource loads | their tables | Parsers on the agent |
| 6 | notifications | `notifications` | The router rules |
| 7 | memos, notes, favorites, avatar and world caches, moderations | their tables | Mostly user-written, low risk |

## Steps

1. **Map (read-only, no code).** For each original table: the VRCXD table, the match key, the
   columns that can differ, and which of them VRCXD refills from VRChat. Anything with no place
   on the server is listed. Output: `docs/db-compare-map.md`.
2. **The diff engine** (`Common/Features/LegacyImport`): per table, the four classes and the
   column differences, for tables 1 and 2. Tests first against a made-up SQLite and Postgres
   pair (made-up `usr_` ids), with the edge cases: a row at the window edge, a clock offset, a
   duplicate, a field that differs, a re-run.
3. **The report:** JSON and Markdown from the one result, with 200 sample rows per table and
   class in the Markdown and the privacy rule above. The existing `GET /1/legacy-import` status carries the result; the
   report is a download beside it.
4. **The page and the command line:** the review table, the per-table choices and the guarded
   overwrite on the Settings page; the same report and the same choices as options on the console
   tool. Browser tests for the guards (nothing is written without the typed confirmation).
5. **The import honours the choices**, including the overwrite with the old values logged.
6. **Extend** the engine to tables 3, then 4 and 5, then 6 and 7, each with its tests.
7. **First real run on the owner's own files.** Triage the causes. Each gap that is a VRCXD bug
   becomes a fix with a regression test (and a ledger tag if it traces to an upstream issue). A
   gap that is the original's own bug is written down and left.

## Rules this keeps

- No VRChat requests. The source file is never written; Postgres is written only by an import the
  owner started with explicit choices.
- No personal data in committed files or outside services; reports are downloads or in an
  ignored folder.
- The importer's keys are the one definition of "same row". If the check finds a bad key, the
  importer is fixed too.
- Every step comes with tests in the same commit.

## Open questions

Answered by the owner:

- **Down or bug?** There is no record of when VRCXD or the agent was down (checked in step 1:
  `game_log_clients` keeps only the latest connection, the heartbeat is in Redis, the server writes
  nothing). Step 2 adds a small uptime marker, a `server_runs` table the server writes while it runs
  (start, heartbeat every 30 s, clean stop), so downtime is known from then on. Sketch and the
  migration it needs: `docs/db-compare-map.md`, "Proposal: an uptime marker". Before it ships,
  gaps stay "unknown", never "up". An agent connection history is optional and waits for the owner.
- **Sample size.** The Markdown report holds 200 sample rows per table and class (the JSON holds
  every differing row).

## Stored state comparisons

Avatar usage, avatar tags, mutual graph links and metadata, profiles, and
imported settings use the importer's row readers. Match them by key, including
the owner for per-account data. Compare the newest profile per user across
accounts. An empty side counts as missing rows on that side. These are snapshots,
so recorder uptime and clock offsets have no bearing on the results.

Settings compare against the imported settings table, not a browser's current
preferences. Skip saved credentials and report equality without showing either
value. These six checks are read-only. The existing import merge rules still apply.
