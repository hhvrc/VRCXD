# Profile, Quick Search and desktop refreshes

Source audit of `13db0f73`. Client paths start at `client/src` and API paths
at `server/API/Controller`. The tests below are recommendations. No live
account was used.

The desktop and Quick Search changes in sections 1 and 2 are implemented.
The profile cache and location rules remain unchanged.

## 1. Prevent another account's desktop state from appearing

`routes/+layout.svelte` calls `refreshDesktop` on every desktop event and
when the socket connects with an owner. Launch, launch options and item
slots also call it. In `lib/agent/desktop.svelte.ts` a late success assigns
the entire result to shared state. A late failure clears the running flags
and capabilities. Neither checks which account or request is current.
On failure some previous fields, including PC names and paths, survive.

Clear owner-specific state when the account changes. Ignore old successes
and failures, and combine events during a read into one trailing read.
Test two accounts with delayed responses in both orders, a disconnect and
a new connection. Check that launch arguments, paths, capabilities and
session times all belong to the new account.

`Desktop/Game.cs` reads the associated PC and previous session times.
The existing `DesktopChanged` message has a client ID and three flags.
It carries neither the owner nor the complete response. Comparing just the
previous client ID can miss a newly connected PC. If this becomes a topic,
resolve ownership on the server and use the same mapping as the endpoint.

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
Every desktop event also qualifies. `sidebar-data.svelte.ts` waits
1.5 seconds with a ten-second maximum. It reads on start and resync too.
Its `#once` shares ordinary reads and queues fresh reads behind the
current one. Several forced reads can therefore accumulate. A client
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
