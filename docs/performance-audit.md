# Favorites and activity performance audit

Measured at `0287a756` with a temporary integration probe against the API host,
Postgres 18, Redis 8 and fake VRChat. Counts describe the work per request.
They exclude login, fixture setup and unrelated sidebar traffic. No production
latency was measured.

## Implementation update

The figures below are the original baseline. The page now calls
`favorites/slots` instead of opening the full picker. `QueryCountTests` and
`VrchatRequestBudgetTests` bound a Favorite Worlds load to ten SQL commands
and one VRChat read. The membership check uses one command. Card queries
project only the fields they need.

The mutual graph now reserves the account before reading friends, and
activity history scans sorted visits in both directions to resolve open
stays and overlaps. The Players sort now asks for the
paged VRChat favorite counts without sending local IDs. Local-only counts
come from the explicit local refresh, one world per second until cancelled.
The old query parameter remains available to older clients.

Full mutual graph refreshes now save up to 20 friends per transaction.
The dense graph test in `QueryCountTests` uses 41 friends with 80 mutuals
each. It allows one read for the friend list and four SQL commands per
batch. Cancellation saves the answers received so far. A later individual
refresh takes precedence over a queued answer for the same friend.

## World and group labels

A page asks for up to 50 stored labels together. The names and pictures it
finds can render before the second request for missing labels finishes. The
browser queues refresh batches separately from stored reads. A refresh
checks the database again, skips complete records and has at most six
VRChat requests in flight. A refusal leaves just that label unresolved.

The mixed-page test in `world-names.test.ts` covers 20 IDs in two HTTP
requests. `QueryCountTests` compares one world and one group with 19 of
each, including the group roles. `VrchatRequestBudgetTests` checks the
calls for missing, refused, already stored and repeated IDs. These are
request counts. End-to-end latency still depends on VRChat and the network.

## Favorite Worlds

To repeat, use `VrcxScenario` to seed 100 worlds as remote favorites in two
groups of 50 before login. Add 100 different local world IDs in one group
through the local endpoint after login. Clear the fake request log before
each GET, wrap `app.GetJsonAsync` in `app.Sql.CountAsync`, and inspect
`app.Sql.Describe()` and `app.Vrchat.Calls`. The routes below are relative to
the account. The first three are issued concurrently by `favorites-view.svelte`
in `load`. The picker follows.

| GET | SQL commands | VRChat GETs |
| --- | ---: | ---: |
| `favorites?type=world` | 4 | 0 |
| `favorites/local?type=world` | 2 | 0 |
| `favorites/local/groups?type=world` | 2 | 0 |
| `favorites/picker?type=world&targetId=` | 6 | 2 |
| Total for one load | 14 | 2 |

Repeating the picker immediately produced the same six commands and both
`auth/user/favoritelimits` and `auth/user` again. The page consumes only
`groups`. Local group edits also call `load` through `changed`.

1. **Separate slot display from the full picker.** For an empty target,
   `FavoriteActions.PickerAsync` sent a group lookup with `WHERE FALSE` and
   a separate `SELECT FALSE`. The two local group reads duplicated the
   preceding endpoint. The page ignores the supporter flag from `auth/user`.
   Reuse the existing slot builder with the group names and counts from
   the list and fetch limits once. Keep the full picker for editing and
   the existing stored-data fallback for unavailable sessions. A first
   target is at most ten SQL commands and one VRChat GET per page load.
   Test the full picker separately for an ungrouped favorite, which has
   a null group even though it exists.
2. **Project before materializing.** Both world card queries in
   `FavoriteQueries` selected full world records, including descriptions
   and capacity. Use `Select` before `ToDictionaryAsync` for the card
   fields. Verify generated SQL as well as response equality. A bounded
   query count alone will miss this cost.
3. **Combine membership checks.** A local-only hit on `favorites/status`
   used two SQL commands. Combine remote and local existence in one
   database query and test remote, local, absent and cross-account cases.

For the optional Players sort, request one remote ID and two local IDs,
repeating one local ID. The probe saw zero SQL commands, three favorite
world pages (offsets 0, 50 and 100) and one GET for each distinct local
world. The last page detects the end of an exact multiple of 50. Keep
deduplication and paging. The client sends every local ID in the URL while
`WorldOccupantsAsync` looks up only the first 100 distinct missing IDs.
Large groups risk exceeding the request line limit or leaving some cards
unranked. Test the limit with realistic ID lengths before changing the
transport. Avoid issuing unbounded batches of individual world reads.

## Other paths reviewed in source

- **Concurrent mutual graph refreshes.** `MutualGraphService.StartFetchAsync`
  checks the job, awaits the friend list and then assigns the job. Two starts
  can pass the check and each launch a full traversal. Only the last job is
  available to cancel. Reserve the account atomically before the first await
  and release it on setup failure. Test simultaneous starts, cancellation
  and restart with a blocked fake response. Preserve the shared mutuals pace.
- **Mutual graph persistence.** Each successful friend in `RunAsync` queries
  known users, deletes links, looks up metadata and saves the replacement.
  Batch database work across a bounded set of friends while preserving
  partial progress, opt-outs and cancellation. Measure SQL separately from
  the required per-friend VRChat requests.
- **Long activity histories.** `UserActivityQueries.OwnStaysAsync` scans
  the ordered visits from the beginning for each open game-log stay and
  scans game-log intervals for each connection stay. All-time reads can
  therefore do quadratic work after the SQL completes. Benchmark a history
  with both sources before replacing scans with an interval index. Keep
  strict overlap boundaries, duplicate joins and the open last stay intact.

Pin SQL and fake call counts in `QueryCountTests` and
`VrchatRequestBudgetTests` when implementing these changes.
