# Live topics

Live topics carry state over `/1/ws` that a client keeps as a local copy. A topic is an independent
stream: the client subscribes once, receives one snapshot, and then receives deltas until it
unsubscribes or the stream closes. Topics complement REST; they do not change the REST routes or
responses.

## Protocol

The envelopes and payloads are defined in `server/Common/Protos/vrcx_live.proto`.

1. The client opens the authenticated `/1/ws` connection and waits for `ServerHello`. Its
   `topics` field is the server's supported topic list.
2. The client sends `Subscribe` with a connection-local `subId`, the topic name and, for an
   account-scoped topic, the account id. The `subId` identifies only this subscription.
3. The server replies with exactly one `TopicSnapshot` for that subscription. `rev` starts at 1.
4. Each `TopicDelta` advances `rev` by one and replaces or removes part of the snapshot.
5. The client sends `Unsubscribe` with the `subId` when it no longer needs the stream. A reconnect
   has no remembered subscriptions, so the client subscribes again and starts from a fresh
   snapshot.

Treat payloads of an unrecognized type as unknown, rather than as an empty value. A client that
receives a delta whose `rev` is not the previous `rev + 1` must not apply it: its copy may already
be stale. It should unsubscribe or replace the old subscription, retaining the displayed value
until a new snapshot arrives.

`TopicClosed` explains streams the server cannot continue. `UNKNOWN_TOPIC`, `UNKNOWN_ACCOUNT` and
`BAD_REQUEST` are terminal for that subscription. `OVERFLOW` means the connection fell behind, and
`ERROR` means the topic could not produce a valid stream. The browser waits one second before
resubscribing after `OVERFLOW` or `ERROR`. Each failure before a snapshot doubles that topic’s
wait up to 30 seconds. A valid snapshot resets it.

## Server

`TopicHub` owns subscriptions for a `/1/ws` connection. It checks account-scoped subscriptions
before starting a topic and numbers every outgoing message for that subscription. Deltas waiting on
one connection are bounded at 256. When another message would exceed the bound, the whole
subscription is closed with `OVERFLOW`; no delta is silently dropped and other subscriptions remain
independent.

Register a topic as one singleton `ILiveTopic`. Put the topic, its writer and any small query
extensions in `server/Common/Features/<Feature>/`. Only the writer for that feature may mutate the
topic's stored data and announce changes. In particular, bulk `ExecuteUpdate` and `ExecuteDelete`
must not bypass the after-commit publication path.

The snapshot builder is also the REST and MCP query. Do not create a second representation for the
same read. Deltas may read only changed rows, but the resulting rows must use the same mapping as
the snapshot.

The `friends` topic reads `FriendQueries.ListFriendsAsync`, so its snapshot is the same list as
`GET /1/accounts/{id}/friends`. `FriendsTopic` shares one feed per subscribed account, coalesces
committed changes for 250 ms, and sends only rows that differ from the last copy. `FriendWriter`
announces friendships, listed user fields, presence, pending-offline state and memo changes after
commit. A feed that fails to read changes closes its subscriptions with `ERROR`.

The `friend_log` topic uses the same unfiltered `FriendQueries.FriendLogAsync`
as the account's Friend Log endpoint. The page and dashboard search the full
history locally. A snapshot groups entries by user. Each delta replaces the
listed users' histories and removes users whose last visible entry disappeared.
The client merges the groups by descending date and key. A name change can
affect older entries, and the first name or trust change can add history for
a baseline friend who has never appeared in the log.

`FriendWriter` announces changes after commit. Requests and hides are scoped
to the owner. A change that can move the first-sync baseline rereads that
account's log, and an import refreshes subscribed accounts. Only changed
histories go over the socket. The topic never calls VRChat.

The `notifications` topic reads `NotificationQueries.Notifications` with hidden rows included, so
its snapshot is the first page of `GET /1/accounts/{id}/notifications?includeHidden=true`: the
newest 500, newest first. Older notifications are only on REST, and a row older than those is not
sent when it changes. `NotificationWriter` announces every notification a `SaveChanges` wrote, and
makes the two bulk changes itself (hiding friend requests answered elsewhere, taking a row off the
page). A removal means the row left the list: it was taken off the page, or it is a friend request
or group notice that was answered. A row shows its sender's name, so the writer also announces a
user's display name changing, and the rows that user sent are sent again in every account.

The `current_instance` topic reads `GameLogQueries.PlayerListAsync`, so its snapshot is what
`GET /1/accounts/{id}/player-list` and the MCP tool `get_current_instance` answer: the instance the
account's game is in (its location, when the account entered and the world's record) and one row
per player, in the order they joined and then by user id. Its state is one instance and not a list
of rows with keys only, so `CurrentInstanceTopic` does not derive from `AccountRowsTopic`: a feed
that shows something that changed reads the whole player list again after the 250 ms window and
sends what differs. A delta carries the instance when anything about it changed, the rows that
changed and the ids of the players who left. A subscription has one snapshot, so the account
entering another instance or leaving the game is such a delta too: the new instance (an empty
location for none), the players who are not in it removed and those who are upserted.
`CurrentInstanceWriter` announces after commit every stay opened or closed (the agent's game-log
batches, the game stopping, the account's own location from VRChat when no PC game runs, the
stays presence opens), and what a row or the header shows: the listed user fields, presence, the
memo, the account's note, moderations and friendships, its home, and the world's record. The bulk
writes that no change tracker sees (removing moderations, setting the home, the Photon stream's
avatar images, the import of a VRCX database) announce through the writer's methods.

The `game_log` topic reads `GameLogQueries.ListAsync` with every type and no filter, so its
snapshot is what `GET /1/accounts/{id}/game-log?limit=500` lists: the newest 500 rows, newest
first, each keyed by its type and id (`OnPlayerJoined:42`). A delta reads only the rows that
changed through `GameLogQueries.RowsAsync`, the same mapping narrowed to those keys. A new row is
not known to be an account's until it is read through that account's scope (an instance it was in),
so `GameLogWriter` announces the rows a unit of work adds or changes (stays, video plays, portal
spawns, events, resource loads) to every subscribed account with `ChangedEverywhere`, and each
account's read keeps its own. A row hidden from the view is a removal for its account. A row shows
the user's name, whether they are a friend or a favorite, and the world's name, so those changing
send the rows that show them again. The topic forgets, without a removal, the rows newer ones push
past its cap (`Forget`), so its copy stays at 500 however long the game runs. The import of a VRCX
database reads every subscribed account's rows again.

The `legacy_import` topic is not an account's: it is subscribed without an `account_id`. Its state
is the one VRCX database upload the server holds, as `GET /1/legacy-import` reports it
(`LegacyImportRuns.Status`). The state is small, so its snapshot and every delta carry the whole
status: after each uploaded part, each step of a check or an import, its end, and a discard.
`LegacyImportRuns` is its writer and announces every change; `LegacyImportTopic` leaves out a
delta that would repeat the last one.

`AccountRowsTopic<TRow>` is the base for a topic of this shape: rows per account with a key, one
shared feed per subscribed account, coalescing, and whole-row upserts and removals. A new topic
overrides the key, the read (everything, or just some keys) and the two payload builders, and its
writer calls `Changed(accountId, keys)` after commit, `ChangedEverywhere(keys)` when which accounts
a new row belongs to is only known by reading it, or `ChangedWhere(match)` when what changed is not
a row's key but something rows show (a sender's name). A topic capped at its newest rows overrides
`Forget` to drop the rows pushed past the cap from its copy. The friends topic predates it and does
the same by hand, because a change to one user reaches every account that has them as a friend.

## Client

`client/src/lib/api/topics.svelte.ts` owns the socket subscription lifecycle. It reference-counts a
shared store by topic and account, subscribes after every `ServerHello`, detects revision gaps, and
resubscribes after reconnects and retryable closes. A subscription the server refuses is `closed`.

A topic is the only way its state reaches the client. There is no REST fallback and no "server
without the topic" case: the web client and the server are released together at one version, so
the server always has the topics the client asks for. The consequence is deliberate: while the
socket is down, what a topic carries is not shown as if it were current. The friend list says it
is waiting for the live connection once four seconds pass without a snapshot, and the
notification center stays empty.

The Player List page and the dashboard's instance widget are the `current_instance` topic's
state (`CurrentInstanceView` in `current-instance.svelte.ts`): they say they are waiting for the
live connection once four seconds pass without a snapshot, and only say the account is in no
instance once the topic has said so.

The friend list (`sidebar-data.svelte.ts`) is the `friends` topic's rows. The notification center
(the sidebar bell) is the `notifications` topic's rows that are not hidden. The Notifications page
shows more than the topic carries, so it reads its pages over REST once when it opens and lays the
topic's rows over them (`notification-log.ts`): for the time the topic covers its rows are the
truth, and older rows stay as read. It does not read again on an event.

The Game Log page works the same way (`game-log-view.ts`). Its table is filtered and searched on
the server, so it reads `GET game-log` when its filters or search change, and again, quietly, when
the live connection comes back; the `game_log` topic's rows that its filters show are laid over
that. While a search is typed the table is what REST found. The dashboard's Game Log widget shows
the newest rows of every type, which is what the topic carries, and reads nothing else.

The `ServerEvent`s for presence, users, friendships, notifications, instance visits and the game
log are still sent and still used, but not to keep these lists: the nav badges, the feed, the status bar's Now Playing, the
sidebar's Same Instance group and the Friend List and Friend Log pages listen to them.

Keep each feature's encoding and reduction in a plain module:

- `client/src/lib/live/topics/<topic>.ts` maps a snapshot and deltas to the feature's value.
- `client/src/lib/live/topics/<topic>.svelte.ts` is the thin shared store wrapper.
- `client/src/lib/__tests__/<topic>.test.ts` covers initial values, deltas and revision gaps.

Consumers do not call the REST client for what a topic carries.

## Adding a topic

1. Add payload cases and comments to `vrcx_live.proto` without renumbering existing fields, then
   regenerate the client protobuf code through `pnpm run check`.
2. Reuse or extract the feature's shared query. Implement a snapshot and ordered delta behavior in
   a singleton `ILiveTopic`; for rows per account, derive from `AccountRowsTopic<TRow>`.
3. Route every relevant write through the feature writer and publish only after commit. Account
   for changes kept outside Postgres, such as Redis presence.
4. Add server scenario tests for the snapshot, each change source, `rev` ordering, gap recovery,
   overflow, unsubscribe and reconnect. Pin SQL round trips for the snapshot.
5. Add the client codec and `$state` store with pure reducer tests, move the consumers to the
   store, and delete the REST read and the event reloads it replaces.
6. Document new lifecycle or payload rules here and update the transport section of
   `server/README.md`.

## The ServerEvent cases and what becomes of them

This section is an inventory, checked against the code on 2026-12-16. It is a plan, not a change:
no case is removed by it. The owner must approve every new topic named here before it is built
(`AGENTS.md`, Architecture rules).

### Status after the consumer moves

The plan below is done for steps 1 to 6, and the tables after this section show the state
before it (kept as the record of what was decided). What changed:

- The seventh topic, `friend_log`, replaces the last Friend Log page and dashboard refetches.
- The `feed` snapshot is the newest 500 rows with a
  `favorite` flag on each; filtered views (search, date, VIP) stay live through that flag.
  The feed page and widget read it, and `live.presence`, `live.present`, `live.events`,
  `live.version` and `feedEventMatters` are gone.
- Topics carry small extra state besides their rows (`AccountRowsTopic` keeps it and a flag set
  says which part changed): `current_instance.pc_game` (the PC session's location, so the
  sidebar's Same Instance does not guess from the game log), `game_log.current_video_play`
  (Now Playing), `friends.initial_user_ids` (a first list is not a new friend, so the Friend
  Log dot stays dark) and `notifications.received_ids` (rows VRChat sent, not rows the server
  wrote while it refreshed, which is what lights the Notifications dot).
- The sidebar's game instance and player set, the nav dots and Now Playing read those topics
  and no longer call `GET /game/instance`, `GET game-log` or patch from `visit` events.
- Still open: step 5 (Friend List page), step 7 (filtering cases out of the socket), step 8
  (`me`). `GET /me` answers from `CurrentUserCache` (60 s) and falls back to one
  `GET auth/user`, so a `me` topic is allowed only if built from the cache or stored data and
  never from a VRChat call.

### The state today

There are five topics, not three (before `feed`). The server lists them in `ServerHello.topics`.

| Topic | Scope | Snapshot | Delta | Snapshot is the same query as |
| --- | --- | --- | --- | --- |
| `friends` | account | `FriendsSnapshot` | `FriendsDelta` (upserts, removed_user_ids) | `GET /accounts/{id}/friends` |
| `notifications` | account | `NotificationsSnapshot` (newest 500, hidden included) | `NotificationsDelta` | `GET /accounts/{id}/notifications?includeHidden=true`, first page |
| `current_instance` | account | `CurrentInstanceSnapshot` (instance and players) | `CurrentInstanceDelta` (instance, upserts, removed_user_ids) | `GET /accounts/{id}/player-list`, MCP `get_current_instance` |
| `photon` | account | `PhotonLobbySnapshot` | `PhotonLobbyDelta` (lobby state and event list patches) | `GET /accounts/{id}/photon` |
| `game_log` | account | `GameLogSnapshot` (newest 500) | `GameLogDelta` (upserts, removed_keys) | `GET /accounts/{id}/game-log?limit=500` |
| `legacy_import` | none | `LegacyImportUpdate` (whole status) | `LegacyImportUpdate` | `GET /legacy-import` |

What still bypasses a topic, found in `client/src`:

| Where | What it does | The topic it shadows |
| --- | --- | --- |
| `lib/people/sidebar-data.svelte.ts` `loadGameInstance`, fed by `sidebar-events.ts` (`visit`, `desktop`) | `GET /game/instance`, plus a player id set patched by hand from `visit` events | `current_instance` |
| `lib/activity/now-playing.svelte.ts` | `GET game-log?types=Location,VideoPlay&limit=1` on own `visit` and `gameLog` events | `game_log` and `current_instance` |
| `lib/components/activity/game-log-sessions.svelte` | uses `game-log/sessions` for paging and reconnect recovery | `game_log` supplies live updates for the unfiltered view |
| `lib/components/layout/app-sidebar.svelte` | nav badges from `notification` and `friendship` events | `notifications`, `friends` |
| `routes/friend-list/+page.svelte`, `routes/friend-log/+page.svelte` | refetch on `friendship` (and `user`) events | `friends` for the list; the log has no topic |
| `lib/api/live.svelte.ts` `apply` | keeps `live.presence`, `live.present` and `live.events` | `friends`, `current_instance`. Only `live.presence` has readers (the feed page and the feed widget). `live.present`, `live.events` and `live.version` have no reader outside this file |

### Who publishes, who reads, what it does, its fate

Publishers are all under `server/Common/`. "Bus" means `LiveEventBus`, which also feeds the
notification router (`NotificationRouter.IsRelevant`: `presence`, `user`, `friendship`,
`notification`, `photon`, `desktop`, `visit` from a game log, and `gameLog` of the router's kinds).
That server-internal use is why the cases must keep being published even after no page needs them.

| Case | Published by | Client consumers | What the consumer does | Fate |
| --- | --- | --- | --- | --- |
| `presence` | `Services/Ingestion/PipelineIngestor.cs`, `PresenceDebouncer.cs`, `Services/Sync/AccountSyncService.cs` | `live.svelte.ts`; `sidebar-events.ts` (own presence); `feedEventMatters` | Stores the latest presence per user in `live.presence` (feed and feed widget read state and location); own presence reloads `GET /me`; a friend's presence reloads `GET /feed` | Feed: needs a new topic (`feed`, below). Friend state in the feed: take it from the `friends` topic and drop `live.presence`. Own profile: see `me` below. The bus keeps it for the router |
| `user` | `LiveChangeInterceptor.cs`, `Features/StatusAutomation/StatusAutomationRunner.cs`, `Services/Automation/AccountAutomation.cs` | `onItemChanged('user')` (user dialog); `quick-search-dialog.svelte`; `friend-log/+page.svelte`; `feedEventMatters`; `sidebar-events.ts` | Dialog reloads one user; quick search reloads `GET /quick-search`; friend log reloads its table; feed reloads `GET /feed` on status, avatar or bio; own change reloads `GET /me` | Dialog: stays an event (the entity design: the server says it changed, the dialog reads again). Quick search: stays an event. Feed and friend log: the new `feed` and `friend_log` topics, or stay until then. The bus keeps it for the router |
| `friendship` | `PipelineIngestor.cs`, `AccountSyncService.cs` | `app-sidebar.svelte` (nav dot); `friend-list/+page.svelte`; `friend-log/+page.svelte`; `quick-search-dialog.svelte` | Lights the Friend Log entry; reloads `GET /friends/details` and the friend log table; reloads the quick search index | Nav dot: read the `friends` topic (a new key is a friend, a removal is an unfriend). The `initial` flag is not in `FriendsDelta`, so the dot needs a rule for the first list. Friend List page: part of `friends` if `friends/details` can be built from `FriendEntry`; to be checked. Friend log: needs its own topic or stays |
| `notification` | `PipelineIngestor.cs` | `app-sidebar.svelte` | Lights the Notifications nav entry when `notificationLightsNav` says so, from the account's filters | Part of the `notifications` topic: light the dot from a delta's new rows. The bus keeps it for the router |
| `visit` | `PipelineIngestor.cs`, `Services/Live/GameLogIngestor.cs` | `live.svelte.ts`; `sidebar-events.ts`; `now-playing.svelte.ts`; `gameLogEventMatters` | Fills `live.present` (unread); own visit reloads `GET /me` and `GET /game/instance`; a game log visit in the game's instance patches the player id set; own visit reloads Now Playing; game log visit refreshes sessions if the topic was refused | Part of `current_instance` for the sidebar's player set and game instance. The sessions view shares the game log stream. Delete `live.present` |
| `account` | `Services/Sessions/AccountSessionManager.cs` | `vrchat-login-gate.svelte`; `sidebar-events.ts` | Shows auto-login countdown and toasts, sets `needsLogin`, reloads `GET /1/accounts`; own change reloads `GET /me` | Stays an event: it is a moment (attempting, success, failed, invalid) with a delay |
| `desktop` | `Services/Live/DesktopClients.cs`, `GameLogIngestor.cs` | The router and older clients | The current layout subscribes to the account's `desktop` topic | Snapshot and replacement deltas share `AccountDesktop.StatusAsync` with REST |
| `content` | `LiveChangeInterceptor.cs` | `onItemChanged` for world, group, avatar; `quick-search-dialog.svelte`; `sidebar-events.ts` | Dialog reloads one item (at most every 30 s); quick search reloads; a group change reloads group instances | Stays an event (entity design). Group instances: no topic proposed |
| `gameLog` | `Services/Live/GameLogIngestor.cs`, `IpcIngestor.cs`, `CrashRelaunch.cs`, `Photon/PhotonService.cs` | `now-playing.svelte.ts`; `game-log-sessions.svelte` (through `gameLogEventMatters`) | Reload Now Playing and the sessions view | Part of `game_log`: Now Playing can read the topic's newest VideoPlay row. Sessions use topic deltas while subscribed. The bus keeps it for the router |
| `instanceQueue` | `PipelineIngestor.cs` | `instance-queue-toasts.svelte` | Shows or dismisses a toast | Stays an event: a moment |
| `credits` | `PipelineIngestor.cs` | `lib/content/credits.svelte.ts` | Writes the balance into the store; `GET /economy/balance` is read once | Stays an event (it carries its value). Gap: nothing reads it again after a reconnect |
| `youtubeBotError` | `GameLogIngestor.cs` | `youtube-bot-error-prompt.svelte` | Opens a prompt once | Stays an event: a moment |
| `contentRefresh` | `PipelineIngestor.cs` | `tools/gallery/+page.svelte`; `owned-purchases.svelte.ts`; `tools/vrchat-store/+page.svelte`; `sidebar-events.ts` | Reloads one gallery tab, the owned purchases, the store, or the favorites | Stays an event: VRChat's own "this kind changed" signal |
| `nowPlayingPosition` | `GameLogIngestor.cs` | `now-playing.svelte.ts` | Moves the playing position | Stays an event. It is not stored. Folding it into `current_instance` would put unstored state in a topic; owner decision |
| `nowPlayingSpec` | `GameLogIngestor.cs` | `now-playing.svelte.ts` | Replaces or clears the playing item; a clear reloads from REST | As `nowPlayingPosition` |
| `customTag` | `Services/Live/IpcIngestor.cs` | `lib/people/custom-tags.svelte.ts` | Applies the change to a cached per-account map | Stays an event. Gap: the map is not read again after a reconnect |
| `agentAlert` | `Services/Live/DebugLoggingCheck.cs`, `MediaSaver.cs` | `agent-alert-prompt.svelte` | Opens a confirm dialog | Stays an event: a moment |
| `photon` | `Services/Live/Photon/PhotonService.cs` | Notification router and older clients | The router still consumes notification details | Player List and notification filters now share the `photon` topic |
| `browserNotification` | `Features/Notifications/Routing/NotificationRouter.cs` | `lib/notifications/noty.svelte.ts` | Shows a toast, speaks, plays the alarm | Stays an event: a delivery to one open page |

### New topic candidates (each needs the owner's approval)

| Candidate | Why | What it replaces | Cost and risk |
| --- | --- | --- | --- |
| `feed` | The feed page and widget still refetch `GET /feed` on `presence` and `user` events, and hold `live.presence` by hand. It is an append-only stream like `game_log`, so `AccountRowsTopic` fits | the two refetches, `live.presence`, `feedEventMatters` | The feed rows come from presence events and several `user_*` change tables, so the writer has more sources than `game_log` had. Bulk writes need care |
| `friend_log` | The Friend Log page refetches on `friendship` and `user` | `watchLive(['friendship','user'])` | Small, but low value on its own; it can wait for `feed` |
| `me` (the account's own profile and location) | Own presence, user, visit and account changes and selected PC transitions refresh `GET /me` | coalesced sidebar refreshes | Needs care: the topic must not call VRChat from the push path (the request budget rule). Check first what `GET /me` really does |

No other new topics are proposed. Entity dialogs (user, world, group, avatar) stay on
event-then-read by design; a topic per open entity would make the server hold per-entity
subscriptions and invite VRChat fetches from the push path.

### Plan, consumer by consumer

Each step is one commit, and each has tests that pin the old behaviour first. None of the first
four needs the server to change.

1. Delete `live.present`, `live.events` and `live.version` from `live.svelte.ts`: they have no
   readers outside it. Check `client/src/lib/__tests__` first for a test that reads them.
2. Nav dots (`app-sidebar.svelte`): drive the Notifications dot from the `notifications` topic and
   the Friend Log dot from the `friends` topic. Decide the rule for the first list first.
3. Sidebar game instance and players: read `current_instance` (the store exists:
   `CurrentInstanceView`). Delete `GET /game/instance` use, the `visit` patching and the `game`
   plan. Keep `me` until the `me` question is answered.
4. Now Playing: read the newest VideoPlay row from `game_log` instead of `GET game-log`. Keep the
   two now-playing events.
5. Friend List page: read the `friends` topic if `GET friends/details` can be built from it;
   otherwise leave it.
6. After owner approval, the `feed` topic, then move the feed page and widget and delete
   `live.presence` and `feedEventMatters`.
7. When no wire consumer of a case is left (`presence`, `friendship`, `notification`), filter it out
   of the socket in `LiveSocketHandler` and keep it on the bus for the router. Never delete a proto
   case; reserve it. Each migrated consumer needs a test for every write source, because
   `ExecuteUpdate` paths publish nothing.
8. Consider a `me` topic with owner approval.

### Open questions for the owner

1. Approve a `feed` topic? It is the largest remaining refetch.
2. What does `GET /me` do on the server (does it ask VRChat)? If it does, a `me` topic needs a
   different design, and the five reloads may be the lesser cost.
3. Should unstored Now Playing state ever be part of a topic, or do `nowPlayingSpec` and
   `nowPlayingPosition` stay events for good?
4. Events that carry their value (`credits`, `customTag`, `nowPlayingSpec`) are lost across a
   reconnect, and only the sidebar and `watchLive` pages read again on `onReconnect`. Fix by a
   read on reconnect, or by topics?
5. `TOPIC_CLOSE_REASON_UNKNOWN_TOPIC` in the proto still says the client "falls back to what it did
   before topics". The rest of this document says there is no fallback. Change the comment?

## Desktop status

The `desktop` topic uses the account's PC assignment and previous session times from
`AccountDesktop.StatusAsync`, shared with the REST endpoint. Each delta replaces the
whole state so a missing capability, path or session time clears its old value.
Changing PC assignment can affect any account using the unassigned PC fallback.
Changes to an assigned PC's game state only invalidate that account's feed.

The layout releases its subscription on disconnect or account change. A new connection
starts with a snapshot. Deploy the server with this topic before updating the client.
Older clients can still read the REST endpoint.

## Photon lobby

Player List and notification filters share the account's `photon` subscription.
The snapshot uses the same in-memory read as REST. The agent's existing
coalescing interval applies. Changed lobby state replaces the players,
timeouts and room information together. Each history patch prepends its new
events to the first `keep` entries of that list, discarding the older tail.
An absent patch leaves the list alone. Keeping zero entries handles a reset
or a late correction. An invalid count or a gap in revisions requires a new
snapshot. While reconnecting, the view waits for that snapshot before it
shows the lobby again.
