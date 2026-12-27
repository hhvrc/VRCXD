# VRCXD server

Run the always-on server with PostgreSQL and Redis, or use [local mode](../docs/local.md)
on one PC with SQLite. Both share the same API, features and web client.

- **The data model** is a normalized relational schema around the things VRChat actually has -
  users, worlds, avatars, groups, instances - with connecting tables between them, instead of
  a mirror of the Electron client's SQLite tables. Every VRChat API call goes through one store
  that upserts into it and records history only when a value actually changed.
- **The backend is laid out like [OpenShock/API](https://github.com/OpenShock/API)**: a `Common`
  library holding the EF Core context, options, services, errors and the shared host wiring;
  an `API` host built on it; a `MigrationHelper` for `dotnet ef`; unit tests against `Common`
  and integration tests that boot the real host with `WebApplicationFactory`. The problem
  details, the exception handler and the controller base follow OpenShock's, as VRCXD's own
  code (`Common/Problems/VrcxProblem.cs`, `Common/ExceptionHandling/`).

Everything server-side is **one process** (`API`): the HTTP API, the pipeline websocket
listener per account, and the Hangfire recurring jobs that pull from VRChat. There is no
separate cron/worker host.

One process is by design, not a limit to lift later: two would each open the pipeline sockets
and pace VRChat requests on their own, doubling what VRChat sees. A single-instance guard enforces
it. At start, before the migrations and before any VRChat call, the process takes a Postgres
advisory lock on a connection of its own, held until it stops (advisory locks are per database,
so it is one lock per database). If another process holds it, the start logs an error, waits up to
30 seconds (a rolling update overlaps old and new for a moment), then fails and exits non-zero. If
the held connection dies later, the host stops and exits non-zero, so a supervisor restarts it.
Do not run two replicas, and do not set `scale: 2`.

Local mode holds `server.lock` in its profile instead. A second process on the same profile fails
at once, without waiting.

```
server/
  Vrchat/               typed VRChat REST + pipeline-websocket client (no persistence)
  Common/               VrcxDb (context, models, Postgres enums, migrations), options,
                        authentication, errors, services (sessions, ingestion, sync),
                        VrcxApplication / VrcxServiceHelper / VrcxMiddlewareHelper
  API/                  controllers (one file per endpoint), request/response models,
                        Hangfire jobs ([CronJob]), the pipeline hosted service, Program.cs
  MigrationHelper/      startup project for dotnet ef
  LegacyImport/         the command line import of an original VRCX database (LegacyImport/README.md)
  Common.Tests/         TUnit: wire protocol + store semantics (Postgres via Testcontainers)
  API.IntegrationTests/ TUnit: the real host, fake VRChat, Testcontainers Postgres
  Testing/              the integration test harness: VrcxScenario and the fakes (Testing/README.md)
  Testing.E2EHost/      one scenario on a real port, for the client's Playwright tests
  docker/               Base + API Dockerfiles, container appsettings
  docker-compose.yml    Postgres, Redis, API, web client, nightly backup
  VRCXBackend.slnx
```

## Configuration

The `VRCX:*` configuration schema, as environment variables:

| Variable                  | Required | Default         | Notes                                                        |
|---------------------------|----------|-----------------|--------------------------------------------------------------|
| `VRCX__DB__CONN`          | x        |                 | Npgsql connection string                                     |
| `VRCX__DB__SKIPMIGRATION` |          | `false`         | Integration tests migrate up front and set this              |
| `VRCX__SINGLEINSTANCE__ENABLED` |   | `true`          | The single-instance guard (above). The test harness turns it off, as each test has its database; `WAIT` (`00:00:30`) and `CHECK` (`00:00:10`) are how long a start waits and how often the held connection is checked |
| `VRCX__REDIS__CONN`       | x        |                 | Current presence, live game client state, pending presence changes, Hangfire jobs |
| `VRCX__IMAGES__DIR`       |          | `image-cache`   | Where VRChat's images are kept on disk. Safe to delete: they are fetched again |
| `VRCX__KEYS__DIR`         |          | `keys`          | Keys that encrypt the stored VRChat session cookies. Keep out of database backups; losing them means logging in again |
| `VRCX__LEGACYIMPORT__DIR` |          | `legacy-import` | Where a VRCX database uploaded from the Settings page waits to be imported. Needs room for the file (often 700 MB or more); emptied after the import |
| `VRCX__LEGACYIMPORT__MAXSIZE` |      | 8 GiB           | The largest such file taken, in bytes                        |
| `VRCX__ERRORREPORTING__DSN` |        | (none)          | A Sentry DSN for the web client's opt-in error reports. Unset: error reporting is off, users are never asked and nothing is sent |
| `VRCX__AGENTUPDATE__DIR`  |          | `agent`         | The agent builds the server hands its agents (Deploy, Agent updates). The release image has them at `/app/agent`; an empty or missing folder means no updates |
| `VRCX__DB__DEBUG`         |          | `false`         | Sensitive data logging + detailed errors                     |
| `VRCX__AUTH__TOKEN`       | x        |                 | The one API token; `VrcxToken:` header or `Authorization: Bearer` |
| `VRCX__METRICS__ALLOWEDNETWORKS` |   | private ranges  | Who may read `/metrics` and `/1/health` (CIDR list)          |
| `VRCX__PROFILING__SERVERTIMING` |    | `true`          | Send a `Server-Timing` header (pace, lock, vrchat, db, redis, total) with every API response |
| `VRCX__PROFILING__SLOWREQUESTMS` |   | `1000`          | Log a warning with that breakdown for API requests at least this slow; `0` turns it off |
| `VRCX__API__PATHBASE`     |          |                 | e.g. `/api` when reverse-proxied on a shared host            |
| `VRCX__MCP__ENABLED`      |          | `false`         | Serve the MCP endpoint `/1/mcp` for AI assistants (see MCP below) |
| `VRCX__VRCHAT__ENDPOINTHOSTS__0`, `__1`, ... | | (none) | Development only: extra hosts a custom VRChat endpoint may use besides VRChat's own domains. The server sends the account's session there, so list only hosts you trust |
| `VRCX__WEBHOOKS__ALLOWPRIVATEADDRESSES` | | `false`    | Let an account's webhook point at loopback and private addresses, also over plain http (see Webhook below) |

Layered appsettings as in OpenShock: `appsettings.json`, `appsettings.Container.json`,
`appsettings.{Environment}.json`, `appsettings.Custom.json`, then environment, user secrets,
command line.

### Local mode

`--local` or `VRCX__LOCAL__ENABLED=true` replaces Postgres and Redis with one profile directory.
[Local mode](../docs/local.md) covers installing, building and backing it up.

| Variable | Default | Notes |
| --- | --- | --- |
| `VRCX__LOCAL__ENABLED` | `false` | The same as `--local` |
| `VRCX__LOCAL__DIRECTORY` | `VRCXD/local` in the user's local application data | The profile: database, token, keys, images and uploaded imports |
| `VRCX__LOCAL__PORT` | `5280` | Listens on `127.0.0.1` only |
| `VRCX__LOCAL__CLIENT` | `web` beside the binary | The static client build, which must hold `200.html` and lie outside the profile. Without it only the API is served |

Local mode ignores the `VRCX__DB__*`, `VRCX__REDIS__*` and `VRCX__SINGLEINSTANCE__*`
settings. It sets the token, the key, image and import directories, the path base, the allowed
hosts and the Kestrel endpoints itself, over any configured value. The other settings apply as usual.

What differs from the Postgres server:

- `vrcxd.sqlite3` is created from the EF model and does not use the migrations. Its version is
  SQLite's `user_version`, and `LocalProfile.StartAsync` upgrades it. A model change needs an
  upgrade step there for existing profiles, besides the Postgres migration.
- Instants are stored as UTC ticks, arrays and JSON as text and enums as integers. Put raw SQL
  behind a typed method in the owning feature. Keep binding and provider selection inside that
  method. Share the statement when only the parameter representation differs. For example,
  Activity passes a time window to each query, and the legacy import target binds bulk rows
  as PostgreSQL arrays or as one SQLite JSON parameter. Test both paths with the same inputs.
- `presence_events` is one table without partitions.
- Presence and live game client state are kept in memory, and presence is restored from
  `presence_events` at start. Pending offline changes are in the database. Hangfire keeps its
  jobs in memory and registers the recurring ones again at start.

## Model

Entity rows are **the latest state**; `*_changes` and event tables are the history. A row can
be a *stub* (`is_stub`): we know the id from a reference (a location tag, an author id, a
notification sender) but have never fetched it. Stubs never produce history when filled in.

| Table | What it is |
| --- | --- |
| `users` | Every usr_ id ever seen: profile, tags + derived `trust_level`. Public usernames are optional and come from user and friend responses. Current presence is in Redis. Shared by all accounts. |
| `accounts` | The VRChat accounts logged into this server (FK to `users`), with the cookie jar so restarts resume sessions and private status presets for each account. The owner side of everything owner-scoped. |
| `friendships` | account ↔ user over time: `started_at`, `ended_at`, `friend_number`. Unfriending ends the row; re-friending opens a new one. This *is* the friend log. |
| `user_display_name_changes`, `user_trust_changes`, `user_status_changes`, `user_bio_changes`, `user_avatar_changes` | Written only when a stored value differs from what VRChat just returned. |
| `presence_events` | Every online/active/offline/location transition, raw, partitioned by month. The record of presence: Redis is rebuilt from it. |
| `instance_visits` | A view: user ↔ instance with `joined_at`/`left_at` and a `source`. Pipeline visits are derived from `presence_events`; game log visits are stored in `stored_instance_visits`. |
| `cached_images` | Which file on disk holds a VRChat image URL. Files are named by SHA-256, so identical images share one. The bytes are never in the database. |
| `worlds`, `avatars` | Content, FK to author in `users`. |
| `instances` | One row per location tag, created when a tag is first seen, filled by `GET instances/…`. FK to world, owner user, group. |
| `groups`, `group_roles`, `group_members`, `group_member_roles` | Groups, roles, memberships (with `membership_status`, `is_representing`, `left_at`) and roles per membership. |
| `notifications` | v1 and v2 feeds in one table (`version`), payload as `jsonb`. |
| `favorite_tags` | Personal labels per account, kind and target. Local and VRChat groups share them. |
| `favorites`, `favorite_groups`, `player_moderations`, `user_notes` | VRChat-side per-account lists, synced wholesale. Favorites retain their position across pages of the last full list. |
| `user_memos`, `world_memos`, `avatar_memos`, `avatar_tags`, `avatar_usages` | VRCXD's own local data. |
| `video_plays`, `portal_spawns`, `sticker_spawns`, `resource_loads` | Game-log facts that are not presence. |
| `server_runs` | One row per start of the server: `started_at`, a heartbeat every 30 s, `stopped_at` on a clean stop (null after a crash, then the last heartbeat is the end). The only record of when VRCXD was down; the import check reads it. Rows older than 400 days go at start. |
| `account_webhooks` | One row per named destination with its account, optional event filter, address (encrypted with the keys in `VRCX__KEYS__DIR`), its masked form, format, switch, what it carries (session alerts, notifications), and the last delivery. |
| `mcp_tokens` | One row per assistant token: its account, name, the SHA-256 of its secret, when the secret was made and when it expires. A revoked token is deleted. |
| `game_log_clients` | One row per log-shipping PC: which account plays there, the logs of the VRChat clients running on it with the account, instance and players of each (`open_logs`), and how far its logs were stored (what a reconnect resumes from). |

Postgres-native enums (`[PgEnum]`, registered through `NpgsqlEnumExtensions`): `user_state`,
`presence_kind`, `visit_source`, `favorite_type`, `instance_access_type`. VRChat vocabularies
it extends without notice (status, membership status, release status, developer type) stay
`text`. Arrays are `text[]`, instants `timestamptz`, JSON `jsonb`, durations `interval`.
Table and column names are explicit snake_case in `VrcxContext`.

## Ingestion

- `VrchatStore` is the only writer. Every method takes the caller's `VrcxContext` and does not
  save, so the caller owns the unit of work. A field an endpoint does not carry is never cleared.
- `PipelineService` (hosted service) keeps one websocket per account open and hands decoded
  events to `PipelineIngestor`. It also picks up accounts logged in since the last tick.
- `FriendSyncJob` (every 5 min) is the original's current user refresh: it applies presence from
  the current user's online/active id lists and diffs the friend list only once the stored one is
  over an hour old; `FullSyncJob` (hourly) pulls groups + roles, favorites, moderations, notes and
  notifications. Both are Hangfire recurring jobs found by `[CronJob]`;
  the dashboard is at `/hangfire` behind the same API token.
- `AccountSessionManager` owns one `VrchatApiClient` per account: login + 2FA, cookie
  persistence, resume at startup, and `session_valid = false` on a 401 instead of retrying.
- Every client shares one `VrchatRatePolicy` (`VrchatRatePolicy.Upstream`), which paces requests
  exactly as the upstream VRCX client paces its own: the friend list's pages at 60 a minute
  (`bulkRefreshFriends`), a user's mutual friends' pages at 5 a second (`fetchMutualGraph`), each
  retrying a 429 with upstream's backoff, and everything else sent as it comes with a 429 handed
  back as the error. VRChat counts per IP, not per session, so each pace is process-wide across
  accounts. The client also keeps upstream's two GET rules: a 403 or 404 is not asked again for
  15 minutes, and an identical GET already under way is shared. One thing goes beyond upstream:
  a 429 that carries `Retry-After` pauses every request from the server until it has passed, and
  the refused request is sent again. Tests pass `VrchatRatePolicy.None`.

## Transport

- **REST** for everything request/response-shaped (below).
- **One websocket, `/1/ws`, carrying protobuf frames both ways** (`Common/Protos/vrcx_live.proto`):
  `ClientMessage` in, `ServerMessage` out. Both envelopes are a `oneof` that grows by adding
  cases; the hellos carry a protocol version. Today the client side sends game-log batches from
  the PC's agent (`GameLogBatch` of `LogEntry`, the shape `agent/src/log_parser.rs`
  produces) and the server side streams `ServerEvent`s (presence, user changes,
  friendships, notifications, instance visits, account sessions) plus `ClientAction`s for the
  PC. Auth is the same token, as a header. A browser cannot set one on the upgrade, so the web
  UI's socket (and its `/1/images` loads) are let in by an HttpOnly, SameSite=Strict cookie
  that any request with the token sets (`MediaCookie`, `POST`/`DELETE /1/auth/media-cookie`);
  its value is derived from the token and opens nothing else. `?token=` still works on those two
  paths for scripts, but puts the token in proxy logs. The web UI generates its
  TypeScript from the same `.proto` (protobuf-es / buf). Clients can also subscribe to live
  topics: independent snapshot-then-delta streams with per-subscription revisions. The friend list,
  the notification center and the Player List come only from the `friends`, `notifications` and
  `current_instance` topics, and the Game Log page and widget are kept current by the `game_log`
  topic; see [`docs/live-topics.md`](../docs/live-topics.md).
- Game-log lines become rows through `GameLogIngestor`: the PC's own instance visits
  (`source = game_log`), other players' visits from OnPlayerJoined/Left, video plays and portal
  spawns. Everything the ingestion writes is announced on `ILiveEventBus` after commit, so a
  REST read right after an event sees it.
- Other event-backed reads move to topics feature by feature; topic design, recovery and extension
  rules are in [`docs/live-topics.md`](../docs/live-topics.md).

## API

Versioned under `/1/…`, every route needs the API token, errors are RFC 9457 problem details
with stable `type` strings (`Login.InvalidCredentials`, `User.NotFound`, …). OpenAPI at
`/openapi/1.json`, Scalar at `/scalar/viewer`, health at `/1/health`, Prometheus at `/metrics`.

| Route | |
| --- | --- |
| `POST /1/accounts/login`, `POST /1/accounts/login/2fa` | Log a VRChat account in |
| `GET /1/accounts`, `DELETE /1/accounts/{id}/session`, `POST /1/accounts/{id}/sync` | Accounts, logout, pull everything now |
| `GET /1/accounts/{id}/friends`, `GET /1/accounts/{id}/friend-log?limit=&before=` | Current friends with presence; friendships over time |
| `GET /1/accounts/{id}/favorites/slots?type=` | Group names, visibility, counts and capacities without loading the full favorite picker |
| `GET /1/accounts/{id}/notifications`, `/moderations`, `/favorites?type=`, `/visits` | The per-account lists the sync mirrors, and the account's own game log |
| `POST`/`DELETE /1/accounts/{id}/friend-requests/{userId}`, `DELETE /1/accounts/{id}/friends/{userId}` | Friend actions on VRChat |
| `GET /1/users/{id}[?refresh=true&account=]`, `GET /1/users/{id}/history` | A user and everything that changed about them |
| `GET`/`PUT`/`DELETE /1/users/{id}/memo`, `GET /1/users/search?q=` | VRCXD's own memo; a live VRChat user search |
| `GET /1/worlds/{id}`, `/1/avatars/{id}`, `/1/groups/{id}`, `/1/instances/{location}` | Same `refresh` semantics |
| `GET /1/locations/labels?ids=[&refresh=true&account=]` | Names and pictures of a page of worlds and groups. `refresh` reads only the ones never fetched from VRChat |
| `GET /1/accounts/{id}/feed?types=&search=&vip=&from=&to=&limit=` | The feed: friends' moves (GPS), online/offline, status, bio and avatar changes |
| `GET /1/accounts/{id}/activity?from=&to=`, `/activity/dates` | Instance activity from the game log, for the chart |
| `GET /1/accounts/{id}/hot-worlds?days=`, `/hot-worlds/{worldId}/friends?days=` | Worlds friends moved into most, and who |
| `GET /1/accounts/{id}/popular-groups`, `/popular-groups/{groupId}/friends` | Groups most current friends are in or, over the last `days` (30), were in the instances of, and who. Memberships come from the groups opened in the user dialog, the group member pages, searches and lookups somebody made, and the accounts of this server; visits from friends' stored moves into Group Public and Group Plus instances. A private group and a members-only instance count only for an account in the group. No request to VRChat |
| `GET /1/accounts/{id}/social/summary`, `/social/me`, `/social/me/timeline?bucket=`, `/social/me/streaks` | The social aggregates (below): a period in one answer, and the account's own playtime, top worlds, buckets and streaks |
| `GET /1/accounts/{id}/social/copresence?audience=&orderBy=&worldId=`, `/social/fading-friends`, `/social/recall?name=&world=&withUserId=`, `/social/users/{userId}/companions` | Who the account spent time with, who it sees less of, finding people it met, and who someone comes with |
| `GET /1/accounts/{id}/social/best-time?userIds=`, `/social/users/{userId}/pattern`, `/social/invites`, `/social/friend-changes`, `/social/circles` | When friends are online, invite and profile-change counts per user, and friend circles from the stored mutual links |
| `GET /1/accounts/{id}/mutuals`, `GET`/`POST`/`DELETE …/mutuals/fetch`, `POST …/mutuals/{userId}/refresh` | The mutual-friend network and its background fetch |
| `GET`/`PUT /1/accounts/{id}/settings` | The original's app settings (screenshot helper, YouTube key, quit fix, resource loads) |
| `GET`/`PUT /1/accounts/{id}/webhook`, `POST /1/accounts/{id}/webhooks/{destinationId}/test` | The original destination for older clients |
| `GET`/`POST /1/accounts/{id}/webhooks`, `PUT`/`DELETE .../webhooks/{destinationId}`, `POST .../webhooks/{destinationId}/test` | Named destinations and individual tests. Addresses are always masked |
| `GET`/`PUT /1/accounts/{id}/notification-settings`, `POST .../import`, `.../do-not-disturb`, `.../test` | What the account is notified about and where (Notifications, below) |
| `GET`/`PUT /1/accounts/{id}/status-automation`, `POST /1/accounts/{id}/status-automation/preview` | The status rules (below), and what they would do right now and why |
| `GET /1/voice/{clientId}/context`, `POST /1/voice/{clientId}/command` | What a command spoken at that PC would act on, and carrying one out ([voice](../docs/voice.md)) |
| `GET`/`POST /1/accounts/{id}/voice-profile` | The account's voice vocabulary, shared by its PCs: avatar names, presets, phrases and preferences. `?includeMatches=true` adds the learned `matches` and `?includeControls=true` the `controls` edits (other names, inversion and linked switches), as older agents refuse fields they do not know; a save without them keeps what is stored. A save names the revision it read and answers 409 `Voice.ProfileChanged` when another PC saved since. The microphone and which commands are allowed stay on each PC, and `/settings` never carries the profile |
| `POST /1/voice/{clientId}/controls` | The agent's report of the worn avatar's OSC controls and recent voice diagnostics: about once a second while the answer says `active` (a page asked for the controls in the last 15 seconds), else every four. The answer hands out a waiting change once. Kept in memory for ten seconds, a change for five, and only for the same PC, game, instance and avatar |
| `GET`/`POST /1/accounts/{id}/voice-controls` | Those live controls, empty when no PC reports any, and a change of their values for the PC to make |
| `GET /1/agent/update`, `GET /1/agent/update/{platform}` | The agent build of the server's own version, per platform (`windows-x64`, `linux-x64`): its SHA-256 and signature, and the file (Deploy, Agent updates) |

### Notifications

The server decides what an account is notified about, with no page open
(`Common/Features/Notifications/Routing/`). It is the original's notification store moved here:
the browser used to decide and relay to the PC through the server, and raised nothing while no
tab was open.

- **Kinds and scopes** (`NotificationKinds`, from the original's
  `shared/constants/feedFilters.js`): 43 event kinds (`OnPlayerJoined`, `Online`, `GPS`, `invite`,
  `friendRequest`, `group.announcement`, `VideoPlay`, `BlockedOnPlayerJoined`, the Photon kinds,
  ...), each with the scopes its options allow in the original: Off/On, Off/VIP/Friends, or
  Off/VIP/Friends/Everyone (VIP is a favorite friend). Which favorite groups count for VIP is
  the account's Favorite Friends Groups setting, unless the channel has its own in
  `favoriteGroups`: `{"desktop": ["friend:group_0", "local:Close"]}`, where an empty list is every
  group and a channel left out follows the account.
- **Channels**, each with a scope per kind: `desktop` (the PC's toast), `xsOverlay`, `ovrToolkit`,
  `overlay` (the agent's own SteamVR overlay) and `wrist` (the wrist feed) go to the PC's agent
  over `/1/ws` as `ShowNotification` and `UpdateWristFeed`. Browser toasts go to open pages
  as `BrowserNotification` events. Webhook posts go to the account's eligible webhooks.
  A listening page advertises `BrowserDelivery` for its selected account. It plays speech
  and alarms using the browser's voice, custom sound and repeat settings. When no page
  claims playback, the assigned PC receives the desktop voice name, volume and repeat
  flag. Copy to server stores up to one minute of 16 kHz mono PCM in `desktop_alarms`.
  Settings reads omit the samples. The router loads them only for desktop alarms and
  at most once per batch. An unassigned PC never receives notification audio.
  Redis keeps the account's Notifications and Friend Log dots, the tray preference
  and type filter across disconnects. Visiting either page clears its own dot and
  Mark All Read clears both. Clearing Redis resets this state.
  The server keeps the same filters and alarm cooldown in either case. The alarm filter
  (`sharedFeedFilters.alarm`) defaults to Off for every kind.
- **Decision** (`NotificationDecider`, no IO): the original's four queues and `playNoty`. A
  scope reads as its queue reads it (the notification and friend log queues let Friends through
  for anyone). Nothing plays that is more than a minute old, the same kind and name plays once
  per time, joins within 30 seconds of the account entering an instance and leaves within 5
  seconds of it leaving are not announced, nor are the account's own. Each toast channel then
  has its When-to-show condition (`desktopToast`, `browserToast`, `notificationTts`,
  `overlayToast`: Never, Desktop Mode, Inside VR, Outside VR, Game Running, Game Closed, Always).
  The wrist feed has none of these rules: it is a list of 25 rows, with travelling friends pinned
  on top. The alarm has the original's `playNotyAlarm` rules in place of `playNoty`'s: the queue's
  own drops and scope, then only once the friends are known, nothing over a minute old, and at
  most once in two seconds per account. It has no When-to-show condition and no once-only rule,
  and the Send Test Notification button never sounds it.
- **Spoken friend alerts** (`speechWatches`, VRCXD's own): up to 64 pairs of a friend and one of
  `Online`, `Offline`, `OnPlayerJoined`, `OnPlayerLeft`, `invite` or `GPS`. A match adds speech for
  that event even where the `tts` column would not, and is otherwise decided as any speech: the
  queue's rules, the When-to-show condition (`notificationTts`, `Never` by default) and Do Not
  Disturb still apply. Two such alerts are at least `speechWatchCooldownSeconds` apart (60 by
  default, 3600 at most), and none is spoken from `speechWatchQuietStart` to `speechWatchQuietEnd`,
  hours of the day in `speechWatchTimeZone`; equal hours mean no quiet time. A watched event is
  spoken only by the account's assigned PC, never by a page and never on a secondary game.
- **Do Not Disturb**: on for an hour, three, or until turned off
  (`POST .../notification-settings/do-not-disturb` with `{"duration": "1h" | "3h" | "untilOff" | "off"}`),
  optionally ending when the game next starts on the account's PC, and by default also while the
  account's own status is Do Not Disturb (busy), as the original plays nothing then. It silences
  `desktop`, `xsOverlay`, `ovrToolkit`, `overlay`, `tts`, `browser` and `webhook`. The wrist feed
  and the notification list keep filling. The alarm sounds through a busy status, as the
  original's does, but not while Do Not Disturb is turned on here. The Send Test Notification button
  (`POST .../notification-settings/test`) bypasses Do Not Disturb but still uses the Event
  filters and never sounds the alarm. Its response lists requested channels. It cannot
  confirm that a toast appeared or a receiver accepted the message.
- **Router** (`NotificationRouter`, run by `NotificationRouterService`): hears every event on
  `ILiveEventBus`, which is only written to after a commit, and the presence changes
  `CurrentInstanceWriter` reports. It handles what gathered as one batch and reads friends,
  favorites, moderations, users and the instance once per batch, so a burst of 80 joins costs the
  same round trips as 8 (`QueryCountTests`). It never asks VRChat. At most five notifications of
  a batch get a picture for the PC.
- **Webhook** (`NotificationWebhookQueue`): per destination, feed posts start at least 3 seconds apart
  (20 a minute at most, under the roughly 30 a minute a Discord webhook takes); what arrives in
  the meantime goes out as one message of up to 20 lines, and the rest is counted in it
  ("and 60 more") and dropped. A single notification is the event `notification`, several
  `notifications`. The queue checks the saved address again before sending. Removing or
  replacing the address discards pending notifications and clears the last result and
  any recovery owed to the previous recipient. A post already in flight can still finish
  at the original address.
- **Settings** are a jsonb column on the account, null until it has its own (the original's
  defaults apply). `PUT` refuses an unknown channel, kind, scope or condition
  (`NotificationSettings.Invalid`). `POST .../import` takes what a browser kept in `localStorage`
  (the original's `sharedFeedFilters` and the single settings) and stores it only while the
  account has none, in one statement, so the first import wins and a later one changes nothing.
- What is kept in memory and lost on a restart: the wrist feed's rows, the once-only map and when
  a spoken friend alert was last delivered.

### Webhook

Each account can have several destinations under **Settings → System → Webhooks**.
Each has its own format, session alerts, feed filters, queue and last result.
See [multiple webhooks](../docs/multiple-webhooks.md) for the API, example
configuration, general test confirmation and the original single destination.

| Event | When |
| --- | --- |
| `session_lost` | VRChat ended the session and the automatic login did not bring it straight back: it answered anything but success (no answer from VRChat, a two-factor code wanted, the saved password refused, no usable saved password), or it has not answered a minute after the loss. A loss the first automatic login repairs is not reported. Sent once per loss, also across a restart. The text says which case it is and what to do. |
| `session_recovered` | The account is collected again, by an automatic login or your own. Only sent after a `session_lost` that was delivered; not after a logout. |
| `test` | The Send test button, or `POST /1/accounts/{id}/webhooks/{destinationId}/test`. Works with the switch off. |
| `notification`, `notifications` | With `feedNotifications` on: what the account's `webhook` column lets through (Notifications, above), one at a time or a burst as one message. |

`discord` sends the JSON a Discord webhook takes (one embed, no mentions). `plain` sends
`{"event", "title", "text", "severity", "at", "fields": [{"name", "value"}]}` with `severity` one
of `info`, `success`, `warning`, `error`, for anything else that takes a POST.

The address lets anyone post to the receiver, so it is stored encrypted with the keys in
`VRCX__KEYS__DIR` (a new keys directory means entering it again), returned only as its host and
last four characters, and never logged. Because the server posts to it from inside its own
network, an address must be `https`, hold no user name or password, and not resolve to a loopback,
private, link-local, metadata or otherwise reserved address; every address a name resolves to has
to pass, and it is checked again when connecting. `VRCX__WEBHOOKS__ALLOWPRIVATEADDRESSES=true`
lets loopback and the private ranges in, also over plain `http` (a receiver on the same machine or
LAN); link-local and metadata addresses stay refused. Redirects are not followed. A try times out
after 10 seconds; a 5xx, a 429 or no answer is tried twice more (after 1 and 5 seconds, or the
receiver's `Retry-After` up to 30 seconds), anything else is not.

`GET /1/accounts` and the MCP `list_accounts` tool carry a `session` object per account: `lostAt`,
`lostReason` (`auto_login_failed`, `auto_login_paused`, `needs_two_factor`, `password_refused`,
`no_saved_password`, `primary_password`), `autoLoginAttempts`, `nextAutoLoginAt` and
`lastWebhookDelivery` (`at`, `event`, `delivered`, `result`) for the original receiver.
`failedWebhooks` counts failed last deliveries across all destinations.

### Safe avatar

`safeAvatarId` in the account's settings (`avtr_` and a UUID; null or empty is off) is the avatar
`SafeAvatarSwitcher` (`Common/Features/Avatars/`) puts on when the account's own game enters an
instance that is not 18+. Entering is the account's own `OnPlayerJoined` in the PC's game log, at
most a minute old and not from before the server started. An instance is 18+ when its tag has
`~ageGate` or VRChat's API said so; one that is not named (`private`) is left alone. A stay costs at
most one `PUT avatars/{id}/select`, beside the ingest and not retried, and none when the server knows the
avatar is on. After a pipeline gap the server treats the cached avatar as uncertain until it
refreshes the account. It is given up when the account leaves first or VRChat takes over a minute. The avatar worn
before is not put back.

### Status automation

Two things can change an account's status for it, and only one of them at a time.

The original's Auto Status (`AccountAutomation.UpdateStatusAsync`, every 3 seconds as upstream's
`updateAutoStateChange`): one status while alone and one in company, from the `autoStateChange*`
fields of the account's settings. It runs while the rules below are off, unchanged.

Status rules (`Common/Features/StatusAutomation/`), VRCXD's own, take over once
`status-automation.enabled` is true. The stored document is
`{enabled, timeZone, order, timeRules[], contextRules[]}`; a rule is `{id, name, enabled, priority,
stopProcessing, conditions, status?, statusDescription?, inviteAutoReply?}`.

- **Evaluation** (`StatusRuleEvaluator`, no IO). Each list is sorted by `priority` (lower first,
  ties in list order). The first enabled rule whose conditions all hold claims each field it sets;
  a later rule may claim fields still free, until a matching rule has `stopProcessing`. `order` is
  `contextFirst` (the default) or `timeFirst`: context rules are asked first because where the
  account is and who is there is the more specific fact, so "in a private instance with friends"
  beats "evenings" and the time rules fill in what is left.
- **Conditions**, all optional and all of which must hold: `timeStart`/`timeEnd` (`HH:mm`, may
  cross midnight) and `weekdays` (0 Sunday to 6, of the day the window started on), read in the
  account's IANA `timeZone` from the tz database NodaTime carries, so a window keeps its wall-clock
  hours when the clocks change; `gameRunning`; `inInstance`; `instanceTypes` (`public`, `friends+`,
  `friends`, `invite+`, `invite`, `groupPublic`, `groupPlus`, `groupOnly`); `groupIds`;
  `minPlayers`/`maxPlayers` (the account included) and `minFriends`/`maxFriends`; `friendIds`;
  `friendGroups` (`friend:group_N`, `local:Name`); `worldGroups` (`world:worlds1`, `local:Name`).
  Time rules take only the time conditions. Everything comes from what is stored
  (`StatusAutomationReader`): the Player List's instance and players, the friends VRChat's presence
  places in that instance, friendships, favorites, and whether a PC of the account reports the game
  running. VRChat is not asked.
- **Triggers** (`StatusAutomationRunner`). Nothing polls. The commits that change an account's
  stay, the players of its instance, a friend's presence there, a friendship or its own status ask
  for an evaluation (through `CurrentInstanceWriter`), as do the game starting or stopping, a PC
  disconnecting and a save of the rules; `StatusAutomationService` evaluates what was asked once a
  second, and `StatusAutomationTickJob` every live account with rules once a minute for the time
  windows. An account whose rules are off is looked at once and then skipped.
- **Writes**. One `PUT users/{id}` per evaluation at most, with only the fields that differ, and
  none when the status already matches. Before a write the current user is read once
  (`GET auth/user`), so a change made in the game a moment ago is seen. Two automated writes of an
  account are at least 3 seconds apart, the interval of upstream's auto status loop
  (`legacy/src/stores/updateLoop.js`, `nextAutoStateChange`); a write that is due sooner waits.
  A failed write is not tried again for a minute.
- **Restore** (`StatusPlanner`, no IO; `accounts.status_automation_state`). When a rule first
  claims a field, the value it had is kept as the baseline and put back when no rule claims the
  field any more (also when the rules are turned off while they hold it). If the status or
  description is then changed by hand, in VRCXD or anywhere else, the server sees it in the current
  user: that value is the new baseline, nothing is put back, and the outcome that was overridden is
  not written again until the rules ask for something else.
- **Invite requests**. A rule's `inviteAutoReply` decides, while it holds, whether invite requests
  from favorites are answered: `false` stops them, `true` answers as Auto Accept Invite Requests is
  set, and every favorite when that setting is off.
- **Limits** checked on save (`StatusAutomation.Invalid`, 400): 32 rules per list, names and ids of
  64 characters, a status description of VRChat's 32, 50 choices per condition, known statuses,
  instance types and time zones.

`POST .../status-automation/preview` answers `{evaluation: {status, statusDescription,
inviteAutoReply, rules: [{id, list, outcome, failed[], claimed[]}], localTime, weekday, timeZone},
context, currentStatus, currentStatusDescription, active, overridden, baselineStatus,
baselineStatusDescription}` for the rules in the body (unsaved) or the stored ones: the editor's
live preview. `outcome` is `matched`, `failed` (with the conditions that did not hold), `disabled`
or `notReached`.

### Social aggregates

The `social/` routes answer questions over a period from what is already stored, each in a
bounded number of SQL statements (`QueryCountTests`) and never by asking VRChat. They are
`Common/Features/Activity`; the Activity page and the MCP tools call the same queries.

- Every route but `circles` takes a period: `window=` (`7d`, `30d`, `24h`, `this week`,
  `last month`, `2026`, `2026-10`, `2026-10-05`, `all`) or `from=`/`to=` instants, and
  `utcOffsetMinutes=` (local time is UTC plus the offset). The offset decides where a calendar
  period begins and which local hour, weekday and day something falls on. The default is `30d`
  (`all` for `recall`, `companions` and `streaks`).
- Time with other players is the overlap of their stay with the account's own stay in the same
  instance, cut to the window, from the game log read through `GameLogScope`: an account never
  counts what another account's PC logged. A stay whose end was never logged runs to the
  account's next stay, a day at most.
- Friends being online (`best-time`, `pattern`) comes from the presence events the VRChat
  connection recorded; `circles` from the mutual-friend links the last fetch stored.
- Every answer carries `summary`, the answer as a sentence, and `caveats`, what the stored data
  cannot know about it ("the game log starts on ...", "only what the server observed").

## MCP

With `VRCX__MCP__ENABLED=true` the API also serves the [Model Context Protocol](https://modelcontextprotocol.io)
at `/1/mcp` (streamable HTTP, stateless), so an AI assistant can answer questions from what the
server has stored: who is online, where someone was, who you played with, the friend log, a
user's history. For Hermes or a paired voice assistant, create a separate **MCP token**
in Settings → Integrations. Copy the endpoint there and supply the secret through the client's
credential store as an `Authorization: Bearer <secret>` header. Use HTTPS or a private tunnel.
Keep secrets out of URLs, shell history and logs. The server refuses a `?token=` query.

Each token works only on `/1/mcp` for one account. It can read `get_voice_context`,
`get_my_avatars`, `get_social_context` and `get_avatar_controls`. It cannot write memos. Tokens are issued
with an expiry, and rotated or revoked without touching the others. Such a caller sees and may
call the tools in `McpSetup.ScopedTools` and no others, always gets its own account, and is never
told of another. A tool is added to that list only after a review of all it can answer. Tokens are
managed with the API token under `/1/accounts/{accountId}/mcp-tokens` (list, create,
`{id}/rotate`, delete). The secret is in the create or rotate answer only; `mcp_tokens` keeps its
SHA-256. It is looked up on every request, so a revoked, rotated or expired secret stops at once.

The original server-wide API token still grants full access. With that token, the tools read Postgres and Redis and never call VRChat (so
they cannot send VRChat anything or change anything there); the only writes are VRCXD's
own user, world and avatar memos. With several VRChat accounts logged in, account-scoped tools
need an `account` argument (`list_accounts` names them) and fail rather than pick one. Lists are
paged (50 rows by default, 200 at most). It is off by default because a client holding the
token reads the whole stored history, as the web UI can. The tools live in `API/Mcp/`; their
query logic is shared with the endpoints in `Common/Features/`.

Beside the lookup tools there is a tool per social aggregate (above), so a question over a period
is one call and not a loop over a lookup tool: `get_copresence_summary`, `get_fading_friends`,
`get_best_time_to_play`, `get_friend_activity_pattern`, `get_my_activity`,
`get_activity_timeline`, `get_activity_streaks`, `get_invite_history`, `get_friend_changes`,
`recall_encounter`, `get_companions_of`, `get_friend_circles` and `summarize_social_period`.
Their results are the aggregate's own, with its `summary` and `caveats`.

- Periods: every tool that takes one takes `timeWindow` (the forms above) or `from`/`to`, and
  `utcOffsetMinutes`. `get_hot_worlds` keeps `days`. A test fails when a tool that takes a period
  or answers in local hours, weekdays or days lacks `utcOffsetMinutes`.
- Users: a user argument takes a `usr_` id or a display name. A name is looked up as `find_user`
  does and taken when one candidate matches it exactly, or is the only current friend among the
  candidates, or was met at least three times as often as the next. Otherwise the result is
  `needsDisambiguation` with the candidates, their `encounterCount` and `lastSeen`, and the
  caller calls again with a `userId`; the endpoint is stateless, so nothing is asked back.
  Results echo `resolvedUser`.
- `search_feed` continues with `cursor` = `nextCursor`, which reads one page however deep it is
  (`offset` still works and re-reads the pages before it). A search needs a bound: `user`, a
  lower time bound (`timeWindow` or `from`), or `allHistory=true`.

## Run

```sh
# dev: any Postgres with an empty database; the API migrates on startup
export VRCX__DB__CONN="Host=localhost;Database=vrcx;Username=vrcx;Password=vrcx"
export VRCX__AUTH__TOKEN="something-at-least-16-chars"
export VRCX__REDIS__CONN="localhost:6379"             # any Redis; presence is rebuilt from Postgres if it is empty
dotnet run --project server/API                        # http://localhost:5280

# prod: see Deploy below
```

## Deploy

The stack is five containers: Postgres, Redis, the API, the web client (Caddy serving the static
build and proxying `/1/...` to the API, websocket included) and a nightly database dump. Browsers
and the agent both use the web container's address; the API itself is not published.

On the machine that runs the server, with Docker Compose:

```sh
git clone https://github.com/hhvrc/VRCXD && cd VRCXD/server
cp .env.example .env        # set PG_PASS and VRCX_TOKEN (16+ chars, e.g. openssl rand -hex 24)
docker compose up -d --build                  # build here, or
docker compose pull && docker compose up -d   # use the images CI publishes from master
```

Then open `http://<server>:5280`, enter the token, and log in to VRChat. On the PC that runs VRChat, give the
agent the same `http://<server>:5280` and the same token (`agent/README.md`).

| Folder (next to the compose file) | Holds | Back it up? |
|---|---|---|
| `postgres-data/` | the database | dumped nightly into `backups/` |
| `backups/` | `vrcx-*.dump` and optional `vrcx-*.friends.json`, `BACKUP_KEEP_DAYS` days of them | copy them to another disk (`BACKUP_DIR`) |
| `keys/` | the key encrypting stored VRChat cookies | optional; losing it means logging in to VRChat again |
| `redis-data/`, `image-cache/`, `caddy-*` | rebuildable state | no |

To make the friend list readable without restoring a database, set `BACKUP_FRIENDS=true`
in the Compose environment and recreate the backup service. Each successful nightly dump
then also exports the current friend IDs, display names and friendship start times for
all accounts in one private JSON file. It uses the same folder and retention as the dumps.
Keep these files private. A failed export leaves the database dump intact.

Restore a dump into an empty database with
`docker compose exec -T db pg_restore -U vrcx -d vrcx --clean --if-exists < backups/vrcx-....dump`

HTTPS: set `VRCX_SITE` to a domain that points at the server and forward ports 80 and 443 to
`VRCX_PORT` and `VRCX_HTTPS_PORT`; Caddy fetches and renews the certificate. Without that the
token travels in plain HTTP, so keep `VRCX_BIND` on the LAN address and do not forward the port.

### Deployment and collection health

This section describes the Postgres server. In local mode `/1/health/ready` checks only that the
SQLite database answers and has no `schema` or `redis` entry.

The CIDRs in `VRCX__METRICS__ALLOWEDNETWORKS` protect all of these routes. Restrict the
same routes at the reverse proxy because the server sees the proxy address. Account reports
contain account IDs. Keep them private.

| GET | Use | Response |
| --- | --- | --- |
| `/1/health/live` | Process liveness and build identity | 200 without contacting PostgreSQL, Redis or VRChat |
| `/1/health/ready` | Installation and traffic readiness | 200 when PostgreSQL, Redis and the applied migration history pass, 503 otherwise |
| `/1/health/accounts` | VRChat collection monitoring | 503 for a lost session, missing or stale friend sync, or an unavailable check |
| `/1/health` | Combined diagnostics | 200 even for degraded accounts, 503 for an unhealthy dependency |
| `/metrics` | Prometheus scrape | Runtime, HTTP, live and collection metrics |

Each health response includes `build.version`, `build.revision` and `build.schema`. A source
checkout normally supplies the Git SHA. When publishing from an archive, pass the full commit
as `-p:SourceRevisionId=...` to dotnet publish or the `SOURCE_REVISION` Docker build argument.
A null revision means the binary cannot establish its identity. After deploying, verify both
the status and the expected commit, for example with the installer's full SHA in `EXPECTED_SHA`:

```sh
curl -fsS --max-time 10 "$API/1/health/ready" |
  jq -e --arg sha "$EXPECTED_SHA" '($sha | length) == 40 and .status == "healthy" and .build.revision == $sha and .entries.schema.data.matchesBuild == true'
```

To inspect a release that supports the flag, run `dotnet VRCX.API.dll --deployment-info`
in its unpacked directory. It prints the build object and exits before reading credentials,
taking the server lock or opening a database connection. For rollback compare the candidate's
`schema.fingerprint` with the **current database** value at
`entries.schema.data.applied.fingerprint` in the readiness response. A 503 can still contain
the applied history. Require a fresh reading after any migration attempt. Stop automatic
rollback on missing evidence or a mismatch, including for older binaries without a manifest.
The fingerprint covers all sorted EF migration IDs, so a shared latest ID alone is insufficient.
It cannot detect manual DDL, changed migration contents or incompatible application data.
The API never downgrades a database.

The account check returns `entries.accounts.data` keyed by account ID. A logged-out or imported
account is `inactive` and requires no recovery. A confirmed session failure is `lost`, with
`sessionLostAt` and the last recovery reason where available. For valid sessions the states
are `never_synced`, `collecting` and `stale`. The five-minute current-user refresh requests
the friend list only once it is over an hour old. The check allows ten more minutes for
scheduling and pagination, then reports `stale` after 70 minutes without a friend-list sync.
Each account reports the last friend and full sync times. A new login can briefly be unsynced. Use the account
webhook above for immediate session alerts.

Prometheus scrapes refresh the checks directly. Collection metrics have no account identifiers.
Useful alert expressions include:

- `vrcxd_accounts{state="collecting"} < 1` for a server expected to track at least one account.
- `vrcxd_accounts{state=~"lost|stale|never_synced"} > 0` sustained for several scrapes.
- `vrcxd_health_check_up{check=~"schema|database|redis"} == 0` for failed dependencies.
- `up{job="vrcxd"} == 0` for a failed scrape, using your configured job name.

`vrcxd_latest_session_loss_timestamp_seconds` is zero when no session is lost.
`vrcxd_oldest_friend_sync_age_seconds` tracks the oldest known sync among valid sessions.
`vrcxd_build_info` labels the revision and migration. The deployment controller supplies
the desired revision and checks it against the running one.

### Agent updates

A release's API image carries the agents built from the same tag, each with its signature, in
`/app/agent` (`vrcxd-agent-windows-x64.exe`, `vrcxd-agent-linux-x64`, and `<file>.sig` beside
each). The server offers exactly those, always as its own version, and an agent whose version
differs from the server's, up or down, replaces itself with the one for its platform while VRChat
is closed (`agent/README.md`, Updates). The server only passes the signatures on: CI signs the
builds with a key the server never has, and the agent refuses a build its own public key does not
verify. An image built here (`docker compose up --build`) holds no builds, so its agents are left
as they are.

To import the original VRCX's database, upload it on the Settings page (Advanced, Import from
VRCX), or run the command line tool; see `LegacyImport/README.md`. The Settings page works in local
mode too. The command line tool writes only to Postgres.

## Develop

```sh
cd server                                         # so its global.json (SDK, test runner) applies
dotnet build VRCXBackend.slnx
dotnet test VRCXBackend.slnx                      # needs Docker
dotnet test --project API.IntegrationTests --treenode-filter "/*/*/McpTests/*"   # one class
dotnet ef migrations add <Name> --project Common --startup-project MigrationHelper \
    --context MigrationVrcxContext -o Migrations  # after changing the model
dotnet ef migrations has-pending-model-changes --project Common --startup-project MigrationHelper \
    --context MigrationVrcxContext                # CI fails when the model and migrations differ
```

`dotnet ef` 11 is pinned in `server/.config/dotnet-tools.json` (`dotnet tool restore`).
Debug builds treat warnings as errors. CI builds with `-c Release` and turns the same rule on by a
switch (`-p:TreatWarningsAsErrors=true` in `server.yml`); a plain local Release build does not, so
build in Debug before committing.

## Not here yet

- Game-log lines with no table (api-request, avatar change, udon exceptions) are acknowledged
  and dropped. Screenshot lines are not stored either; they only trigger the agent's
  metadata action.
- Momentary counts VRChat reports (occupants, heat, popularity, online members, instance user
  counts) are deliberately not stored; anything relative to the viewing account (membership,
  friendship, favorites, moderations) lives in a connecting table, never on the entity.
