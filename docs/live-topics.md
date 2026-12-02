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
resubscribing after `OVERFLOW` or `ERROR`.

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
