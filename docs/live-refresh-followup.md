# Profile, Quick Search and desktop refreshes

Source audit of `13db0f73`. Client paths start at `client/src` and API paths
at `server/API/Controller`. The tests below are recommendations. No live
account was used.

The desktop and Quick Search changes in sections 1 and 2 are implemented.
The profile cache and location rules remain unchanged.

## 1. Prevent another account's desktop state from appearing

The layout subscribes to the account's `desktop` topic. The snapshot and
each replacement use the same account assignment and session times as
`GET /desktop`. Releasing the subscription or losing the connection clears
PC capabilities, launch arguments and paths. Only a change of PC, game or
connection state triggers a profile refresh from this topic.

## 2. Refresh Quick Search only when the index could change

`lib/nav/quick-search.svelte.ts` loads the index on open and discards
responses from another account. Two reads of the same account can still
finish out of order. `lib/components/dialogs/quick-search-dialog.svelte`
listens while open for all friendship, user and content events. It waits
200 ms after a burst with a one-second maximum. It has no reconnect
callback. A missed change can remain invisible until another event or
reopening. A failed read silently leaves the old index in place.

`QuickSearch/QuickSearchController.cs` calls
`server/Common/Features/QuickSearch/QuickSearchQueries.cs`. The five
list queries read friends with memos and notes, favorites, avatars,
worlds and groups from Postgres. There is no VRChat request. Filter
friendship events by owner and skip unrelated user fields such as
status and trust. Keep changes to images and names. Test memo, note,
membership and local favorite changes independently before assuming
that the three event kinds cover them.

First pin a reconnect while open, an old response arriving last, another
account's friendship, a burst and closing before the timer fires. Count
GETs and verify the final results. Keep the index lazy when closed.

## 3. Preserve the profile cache and current location rules

`lib/people/sidebar-events.ts` selects the owner's presence, visits,
account events and changes to display name, status, trust or avatar.
Changes to the selected PC or its game state also qualify. `sidebar-data.svelte.ts` waits
1.5 seconds with a ten-second maximum. It reads on start and resync too.
Its `#once` shares ordinary reads and combines refreshes received during
a read into one trailing read. Account changes cancel the queued work. A client
`loadMe(true)` still sends a plain GET without `refresh=true`.

`Profile/Me.cs` uses the live session's cached profile for 60 seconds.
A miss or explicit refresh can call VRChat's `auth/user`. The pipeline
updates fields without extending that lifetime. Location is resolved
separately on every read, with the running game's log taking priority.
`VrchatRequestBudgetTests.The_own_row_is_answered_from_the_last_auth_user_for_a_minute`
protects the cache boundary.

Coalesce queued refreshes to one trailing read without losing the last
location change. Test a slow GET spanning a reconnect and a desktop
event, an account change while queued, and the cache boundary with
the fake clock. Any future profile topic should publish stored changes
without calling VRChat on subscription or delivery. No new topic is
needed for these client guards.

The shared client in `lib/api/client.ts` combines identical outstanding
GETs. Writes and incoming socket messages clear that sharing. Earlier
callers still receive their answers, so each consumer needs its own
checks for stale results.
