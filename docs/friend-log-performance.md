# Friend Log database reads

Measured on Windows with the .NET 11 Debug build and the scenario's local
PostgreSQL 18 and Redis containers. The baseline was `13db0f73`. Both
runs used the same synthetic account and the real websocket with fake
VRChat. No account data was used.

| Operation | SQL commands before | SQL commands after | Median before | Median after |
| --- | ---: | ---: | ---: | ---: |
| Subscribe and receive 10,000 entries | 9 | 3 | 58.79 ms | 63.48 ms |
| Store a trust change and receive one updated history | 9 | 3 | 8.37 ms | 5.43 ms |

The measured change to a single history was about 35% faster. The full
snapshot was about 8% slower in this sample. Its times overlapped widely
(48–96 ms before and 51–93 ms after). The reliable improvement is six
fewer SQL commands per path. These local timings do not establish a
production latency improvement for opening the log.

## What changed

`FriendQueries.FriendLogAsync` combines the five sources with SQL
`UNION ALL`. It excludes hidden entries against the account and row key
in Postgres, and finds the next rename with the existing user and time
index. The old code fetched all hidden keys and a second list of every
name change for users whose names it had to reconstruct. Requests keep
their recorded names. The two earliest friendship timestamps suffice
to determine whether a first-sync baseline exists.

The first command checks account visibility on subscribe or writes a
trust change on update. The other two read the first-sync baseline and
the combined history. A paged REST or MCP read also finds the last
timestamp on the page before loading all ties. The client still receives
the full initial history for local search. An import or a friendship
change that may move the baseline can still require a full server read.

## Measurement and regression coverage

The fixture in `QueryCountTests.A_large_friend_log_and_one_changed_history_use_bounded_queries`
uses 1,000 users with one friendship, one rename and eight alternating
request and cancellation entries each. The measurements repeated the
following cycle eight times, excluding the first cycle from both medians.

1. Open a live connection, reset the SQL counter and time from subscribing
   until the snapshot arrives.
2. Reset the counter and time from adding a trust change through saving
   and receiving the delta. Append one change per cycle to the same user.
3. Unsubscribe and wait for the account feed to be released so the next
   subscription cannot reuse it.

The benchmark set coalescing to zero to isolate query and delivery time.
Normal delivery still uses a 250 ms window. The committed test uses that
normal setting, runs one cycle and checks command counts, row counts and
names on both sides of the rename. It has no wall-clock threshold.
`FriendLogPagingTests` checks hidden rows, equal timestamps and the
equivalence of the paged and unpaged results.
