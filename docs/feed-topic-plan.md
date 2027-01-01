# Plan: a `feed` live topic

Status: a plan, not a change. Nothing here is built. The owner must approve the topic first
(`AGENTS.md`, Architecture rules: "ask the owner before adding another"). Checked against the
code on 2026-12-16.

## What it replaces

Two clients read `GET /1/accounts/{id}/feed` again whenever a socket event might have added a row:

- `client/src/routes/feed/+page.svelte` (`lookup`, called by `watchLive(feedEventMatters, lookup, 750)`).
- `client/src/lib/components/dashboard/feed-widget.svelte` (`load`, the same `watchLive`).

`feedEventMatters` (`client/src/lib/people/sidebar-events.ts`) is true for a friend's `presence`
event, and for a friend's `user` event that changed `status`, `avatar` or `bio`. Both clients also
read `live.presence` (`client/src/lib/api/live.svelte.ts`) to show a user's state and location in
the row's context menu. After this plan they read the `friends` topic for that
(`sidebarData.friendOf`, which the feed page already uses as a fallback), and `live.presence`,
`feedEventMatters` and the two `watchLive` calls go away.

## The rows today

One row is a `FeedEntry` (`server/Common/Features/Feed/FeedService.cs`). It is a union of four
tables, restricted to the account's friends (the `friendships` rows of that owner, ended ones
included), newest first:

| Feed type | Source table | Row id is |
| --- | --- | --- |
| `GPS`, `Online`, `Offline` | `presence_events` (`PresenceEvent`), by `Kind` and `PreviousState` | the event id |
| `Status` | `user_status_changes` | the change id |
| `Bio` | `user_bio_changes` | the change id |
| `Avatar` | `user_avatar_changes` | the change id |

Ids are per table, so the row's identity is `(type, rowId)`; the client already keys rows as
`row:{rowId}:{type}` and the cursor orders ties by source. The new key is `"{Type}:{RowId}"`
(`GPS:812`), as the game log's is `"OnPlayerJoined:42"`. A `GPS`, `Online` and `Offline` row of
one event never exist together: the kind decides the type, so the key is stable.

A row also shows things that are not in its own table: the user's current display name, the
world's name and the group's name of its location, and (for `GPS` and `Offline`) the previous
location's world and group names. Those make a row change after it was written.

`GET feed` takes filters: types, search, vip (favorite friends only), a date range, excluded
user ids (up to 500), a limit up to 100000, and a cursor (`After`, used by older pages through
MCP). The page sends its own `maxTableSize` (default 500) as the limit, or the search limit when
a search is typed. The widget asks for 500 and shows 100.

## Snapshot: a window, and REST for the rest

The topic must not hold unbounded history. Follow `game_log` exactly:

- The snapshot is the newest `Cap = 500` rows of every type, unfiltered, newest first. It is
  the same query as `GET /1/accounts/{id}/feed?limit=500`: `FeedService.QueryAsync` with
  an empty `FeedQuery` and `Limit = 500`. No second mapping.
- Older rows, filtered views (types, vip, search, dates, excluded users) and a larger table size
  are REST only. REST is not a fallback for the topic; it is the paging and filtering read, as
  `GET game-log` is for the Game Log page.
- The topic forgets, without a removal, the rows newer rows push past 500 (`Forget`, as
  `GameLogTopic`), so its copy stays at 500 however long the server runs. A forgotten row that
  changes is read again by key and sent again; the client keeps rows it has and the page's merge
  rule (below) drops what is older than the topic's floor only as REST read it.
- Cost of a snapshot: `FeedService.QueryAsync` is up to four queries (one per source), the
  friend subquery inlined, one favorites query when vip, and one `LocationQueries.NamesAsync`.
  That is about five round trips with no per-row query. Pin it in `QueryCountTests`.

How the page uses it, as `game-log-view.ts` does: it reads REST when it opens, when its filters or
search change, and quietly when the live connection returns; it lays the topic's rows over the
REST rows (`mergeFeed`). For the time the topic covers its rows are the truth. Rules:

- A search, a date range or vip: the table is what REST read, as the Game Log page treats a
  search. The refetch on `presence` goes away, so these views would not update live. Open
  question 1 decides whether that is acceptable or `isFavorite` goes on the row.
- Types and excluded users are applied to the topic's rows in the client (`feedRowMatches`),
  exactly as `GET feed` applies them. No server change.
- The widget reads only the topic (it shows 100 of the newest 500, with its own type filters).

## Rows on the wire (a sketch, not an edit of `vrcx_live.proto`)

Do not renumber or reuse anything. New payload cases take the next free number (15) in both
oneofs, `TopicSnapshot.payload` and `TopicDelta.payload`.

```proto
// The account's feed as GET feed lists it with no filter: the newest 500 rows, newest first.
// Older rows and filtered views are only on REST.
message FeedSnapshot {
    repeated FeedRow rows = 1;
}

// Whole rows, as the game log's: an upsert replaces the row with its key or adds it (a new
// event, or a name a row shows that changed), a removal drops it (avatar rows purged).
// Upserts newest first.
message FeedDelta {
    repeated FeedRow upserts = 1;
    repeated string removed_keys = 2;
}

// One row of GET feed. Which fields are set depends on type; strings are empty and the optional
// numbers unset when the row has none.
message FeedRow {
    // Type and row id, "GPS:812".
    string key = 1;
    // GPS, Online, Offline, Status, Avatar or Bio.
    string type = 2;
    int64 row_id = 3;
    google.protobuf.Timestamp created_at = 4;
    string user_id = 5;
    string display_name = 6;
    // GPS, Online, Offline.
    string location = 7;
    string world_name = 8;
    string group_name = 9;
    string previous_location = 10;
    string previous_world_name = 11;
    // Milliseconds at the previous location (GPS) or at location (Offline).
    optional int64 time_ms = 12;
    // Status.
    string status = 13;
    string status_description = 14;
    string previous_status = 15;
    string previous_status_description = 16;
    // Bio.
    string bio = 17;
    string previous_bio = 18;
    repeated string bio_links = 19;
    repeated string previous_bio_links = 20;
    // Avatar.
    string owner_id = 21;
    string previous_owner_id = 22;
    string avatar_name = 23;
    string previous_avatar_name = 24;
    string current_avatar_image_url = 25;
    string current_avatar_thumbnail_image_url = 26;
    string previous_current_avatar_image_url = 27;
    string previous_current_avatar_thumbnail_image_url = 28;
}
```

Two traps found in the code:

- `FeedEntry.BioLinks` and `PreviousBioLinks` are `string[]?`. An empty list and "none" must stay
  distinguishable only if a consumer cares; the page does not, so repeated fields are enough.
  Check the page's bio rendering before relying on it.
- `Time` is nullable; the client's `FeedEntry` type expects it absent, not 0. Use `optional`.

## Deltas

The delta is whole rows, like `game_log`. Three kinds of change, all of them an upsert or a removal:

1. A new row. A friend's presence changed (a `PresenceEvent` added), or a status, bio or avatar
   change was stored (`UserStatusChange`, `UserBioChange`, `UserAvatarChange` added).
2. A row changed because something it shows changed: a user's display name, a world's name, a
   group's name.
3. A removal. The avatar feed purge (`AvatarFeedCleanup.PurgeAsync`) deletes rows.

Not every `PresenceEvent` is a feed row (the query filters kinds and `PreviousState`; a first
sighting has `PreviousState == null`). The topic never decides that: it asks `FeedService` for the
keys and sends what the query returns, as `AccountRowsTopic` does (a key asked for and not
returned is a removal, a row not in the feed's copy is an upsert).

## The server writer

Only `FeedWriter` announces feed changes, as `GameLogWriter` does. Files, all under
`server/Common/Features/Feed/`:

- `FeedTopic.cs`: `FeedTopic : AccountRowsTopic<FeedRow>`, `TopicName = "feed"`, `Cap = 500`.
  `KeyOf` is `row.Key`. `ReadAsync` calls `FeedService.QueryAsync` (everything with `Limit = Cap`,
  or the rows for `keys`). `Forget` as in `GameLogTopic`. `ToSnapshot` and `ToDelta` order newest
  first, then by key. Public static `Row(FeedEntry)` maps a row once for both.
- `FeedService.QueryAsync` needs one small extension: read just some keys (`FeedQuery.Keys`, as
  `GameLogQueries.RowsAsync` does). Same mapping, narrowed. Parse the key to `(source, id)` and add
  `Where(id in ...)` to each source's query. Keep the filter code in one place.
- `FeedWriter.cs`: a `CommitHook : CommitAnnouncer` registered like
  `GameLogWriter.CommitHook` in `server/Common/VrcxServiceHelper.cs` (line 53 area), plus the
  topic registration next to line 292. Its `Collect` reads the change tracker:

  | Tracked entity | Announces |
  | --- | --- |
  | `PresenceEvent` added | `ChangedEverywhere(["Online:id","Offline:id","GPS:id"])`, see below |
  | `UserStatusChange`, `UserBioChange`, `UserAvatarChange` added | `ChangedEverywhere(["Status:id"])` etc. |
  | `User` modified with `DisplayName` modified | `ChangedWhere(row => ids.Contains(row.UserId))` |
  | `World` modified with `Name` modified | `ChangedWhere` on rows whose location or previous location is in that world |
  | `Group` modified with `Name` modified | the same for group ids |
  | `Friendship` added, or `EndedAt` modified | `Changed(owner, null)`: read that account's window again (an added friend brings older stored rows into the feed; rare, so one read) |

  A new row is not known to be an account's until the query reads it through that account's
  friends, so new rows use `ChangedEverywhere`, as the game log does. The cost is one keyed read
  per subscribed account per coalesced batch, not per row. Open question 3 asks whether to narrow
  it with the user id: `ChangedAnywhere` wakes only feeds that sent a row of that user, but a
  friend's first row is not in any copy yet, so that cannot be the only call.
- A `PresenceEvent` id gives one key by its kind, which the writer knows from the tracked entity
  (`Kind`, `PreviousState`): it can name the single key instead of three. Keep the three-key
  form only if the kind-to-type mapping would otherwise be copied into the writer; copying it
  breaks "the snapshot builder is the code that serves REST". Prefer announcing all three
  candidates and letting the query say which exist.
- The bulk write: `AvatarFeedCleanup.PurgeAsync` uses `ExecuteDeleteAsync`, which no change
  tracker sees. It must call `FeedWriter.AvatarRowsPurged(accountId)` (a `Changed(accountId, null)`
  after the delete, since the purge can remove rows of shared friends from other accounts' copies
  too; the purge keeps rows of friends another account has, so only this account's copy changes).
  The auto cleanup (`RunAutoCleanupAsync`) goes through `PurgeAsync`, so one place.
- The legacy import of a VRCX database writes presence and change rows in bulk:
  `FeedWriter.HistoryImported()` calls `topic.AllChanged()`, as `GameLogWriter.HistoryImported`
  does. Find the call site next to the game log's in `server/Common/Features/LegacyImport/`.
- Presence rows are written in `VrchatStore` (`db.PresenceEvents.Add` near line 530) and the
  `user_*_changes` rows near lines 159, 330, 349 and 384, all as tracked entities, so the commit
  hook sees them. The pending-offline path and the `PresenceDebouncer` end in the same store
  writes; confirm with a scenario test that a debounced offline reaches the topic.

`FeedController` and `FeedTools` (MCP) keep calling `FeedService`; the topic reads the same class.

Architecture check (`ArchitectureTests`): the topic and writer are in the feature folder, no
controller touches the context, no allow-list entry is added.

## The client

Files:

- `client/src/lib/live/topics/feed.ts`: pure. `FEED_TOPIC = 'feed'`; `feedEntryFromRow` (proto
  row to the existing `FeedEntry` of `lib/api/types.ts`, empty strings to `undefined`, `bigint`
  to `number`); `applyFeedSnapshot`; `applyFeedDelta` (upserts replace by key, removals drop,
  newest first with the tie order the server uses: time, row id, source); `feedCodec`.
- `client/src/lib/live/topics/feed.svelte.ts`: thin store, `feedTopic(account)` over
  `subscribeTopic`, as `game-log.svelte.ts`.
- `client/src/lib/activity/feed-view.ts`: pure `mergeFeed(live, rest, query, max)` and
  `feedRowMatches` (types and excluded users), the sibling of `game-log-view.ts`. The existing
  `feed-filters.ts` stays for the filter settings.
- The feed page: keep `lookup` for open, filter change and reconnect; delete the `watchLive`
  effect and `live.presence` reads; show topic rows through `mergeFeed`. Say when the socket has
  not delivered (four seconds, as the friend list does), rather than show an empty feed as
  current. Row keys should move to the server's `key`.
- The widget: read `feedTopic` only; delete `load`, the `watchLive` and the REST read.
- Delete `feedEventMatters` and its tests, and `live.presence`. `live.present`, `live.events`
  and `live.version` are already listed for deletion in `docs/live-topics.md`; that is its own step.
- Strings: none new except the "waiting for the live connection" line, which exists for the friend
  list (reuse its message; check `client/src/lib/localization/en.json`).

## Tests

Server integration (`server/API.IntegrationTests/Tests/FeedTopicTests.cs`, through `VrcxScenario`,
modelled on `GameLogTopicTests`):

- the hello lists `feed`; the snapshot equals `GET feed?limit=500` row for row.
- each source: a friend's presence move, online, offline; a status, a bio and an avatar change
  reach the subscriber as an upsert, with `rev` counting up without a gap.
- a non-friend's presence adds no row; a user who becomes a friend brings their stored rows.
- a display name change, a world rename and a group rename send the rows that show them again.
- the avatar purge sends removals; the legacy import sends the rows again.
- account isolation: a second account's subscriber gets only its friends' rows.
- coalescing: a burst of changes in one window is one delta; no delta for a change nobody sees.
- the cap: more than 500 rows keeps the copy at 500 (`Forget`); an older row is only on REST.
- unsubscribe, reconnect (fresh snapshot), overflow (`TopicClosed` `OVERFLOW`).
- `QueryCountTests`: the snapshot of an account with 300 friends and 500+ rows is under a bound
  (start from 12, as `MaxGameLogSnapshotTrips`, and measure). A delta read for a batch of
  changed keys is bound too, and not per row.
- Request budget: no new test needed, the topic never calls VRChat. State it in the commit body.
- Tag nothing with `Issue(n)`/`Pr(n)` unless an upstream item is covered; none is, by this plan.

Client (vitest, `client/src/lib/__tests__/feed-topic.test.ts` and `feed-view.test.ts`): snapshot
mapping (empty strings, bigint, bio links), upserts, removals, newest-first order with ties, a
delta with an unknown payload case, `mergeFeed` (floor rule, hidden rows dropped, filters,
excluded users, a search shows REST). The topic store's revision-gap handling is already tested
in `topics.svelte.ts`'s own tests; add a feed case only if the codec has its own.

Browser (`client/e2e`, Playwright, against `server/Testing.E2EHost`): one flow. Open the feed page,
make a friend change status through the host's fake VRChat pipeline, see the row appear with no
reload, and see the table not refetch (count requests to `/feed`: one at open). Keep the existing
smoke test for the page. Playwright and Docker are needed to run it; not run here.

## Step order (each step is one commit and leaves the app working)

1. Server, key read: `FeedQuery.Keys` and `FeedEntry` key (`Key` property), covered by a
   `FeedService` test that the keyed read returns what the unfiltered read returns for those rows.
   No topic yet. REST unchanged.
2. Proto and server topic with no writer: `FeedSnapshot`, `FeedDelta`, `FeedRow`, `FeedTopic`,
   registration, `ServerHello.topics`. Snapshot tests and the `QueryCountTests` pin. Regenerate the
   client protobuf (`pnpm run check`, do not hand edit `client/src/lib/gen`).
3. `FeedWriter` and its commit hook: new rows (presence, status, bio, avatar), then name changes,
   friendship changes, the avatar purge and the import, each with its scenario test. Land the
   new-row source first (it is the one the clients need); the rest can follow in later commits
   without breaking anything, but the client switch (step 5) waits for all of them.
4. Client codec, reducer, store and `feed-view.ts` with vitest. Nothing uses them yet.
5. Switch the feed page and the widget to the topic and delete the REST refetch, `watchLive` and
   `feedEventMatters`. The e2e flow lands here. A change file in `.changes/` (a user notices:
   the feed updates by itself, with no reload): `kind: changed`, title in the imperative.
6. Replace `live.presence` reads with `friendOf` and delete `live.presence`, in the same commit as
   step 5 if the page already falls back to `friendOf`, else as its own.
7. Update `docs/live-topics.md` (the topics table, the Server and Client sections, the candidate
   list) and `server/README.md`'s transport section.

Steps 1 to 4 change nothing a user sees, so they are safe to land one at a time. Step 5 is the
only visible change. If step 5 goes wrong it is one revert.

## Risks

- The writer has more sources than the game log had (four tables plus names plus friendships plus
  two bulk writes). Missing one means a stale feed and no error. The "each change source" tests
  in step 3 are the guard; add one for every writer path found later.
- `ChangedEverywhere` on every presence event wakes every subscribed account. Presence events are
  frequent (every friend move, for every account on the server). The coalescing window bounds the
  reads to one per account per 250 ms. Measure with a scenario of many accounts and friends before
  step 5.
- Name changes use `ChangedWhere`, which makes every feed look at every row in its copy. Same
  cost as the game log's today; bounded by 500 rows per account.
- A feed row is larger than a game log row. 500 rows per subscribed account sit in memory in the
  server's feed copy. Fine for this server's scale; say so if the account count grows.

## Open questions for the owner

1. Vip, date range and search views: are they allowed to stop updating live (the table is what
   REST read, refreshed by the user), as the Game Log page does for a search? Or should
   `is_favorite` go on `FeedEntry` and `FeedRow` (then vip filters locally, and the writer also
   announces favorite changes as the game log's does)? Dates and search stay REST either way.
2. Is 500 the right window? It matches the default table size and the widget's read. A user who
   sets a larger table size gets the topic's 500 over a larger REST read, so rows between 500 and
   their size are as REST read them until the page is reopened.
3. Should the topic carry rows of friends who are no longer friends? Today the query keeps them
   (ended `friendships` rows stay). Keep that, or limit to current friends? The first keeps the
   topic equal to REST.
4. May the page lose live updates in a filtered view, and is the "waiting for the live connection"
   line after four seconds the right behaviour when the socket is down (the friend list does it)?
5. May `live.presence` go in the same commit as the page switch, or does the owner want the
   `friends` topic checked first for every field the context menu uses (state and location)?
6. `friend_log` (page refetching on `friendship` and `user`) has the same shape and the same
   writer sources. Plan it with `feed` (one writer) or after?
