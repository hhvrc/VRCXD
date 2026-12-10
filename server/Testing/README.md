# VRCX.Testing: the integration test harness

`VRCX.Testing` runs the real server (the `API` host, its controllers, ingestors, stores, Postgres
and Redis) against a fake VRChat. Every test gets its own world:

| Piece | What it is |
| --- | --- |
| `SharedContainers` | One `postgres:18` and one `redis:8-alpine` container per test run (Testcontainers, so Docker must be running). Each scenario gets a fresh database cloned from a migrated template (`CREATE DATABASE ... TEMPLATE vrcx_template`, a few ms) and its own Redis logical database. |
| `VrcxScenario` | The entry point. Starts the API host (`WebApplicationFactory<Program>`, in memory or on a real Kestrel port) wired to all the fakes below. Background hosted services are off; their work runs on demand through `app.Jobs`. |
| `FakeVrchatApi` (`app.Vrchat`) | A stateful VRChat: users, friends, worlds, avatars, groups, instances, notifications, favorites, moderations, notes. Modelled GETs answer from that state; writes that the server's flows rely on (favorites, moderations, notification hide/accept, profile edits) change it; other writes answer `200 {}`. Unknown GETs are 404 with VRChat's error envelope. Records every request. A URI outside `/api/1/` throws, so nothing leaves the machine. |
| `FakeImageFetcher` (`app.Vrchat.Images`) | The image cache's downloader. Every image is a 1x1 PNG. |
| `FakePipeline` (`app.Pipeline`) | VRChat's pipeline websocket. Frames go through `PipelineEvent.Parse` and `PipelineService.DispatchAsync`, exactly the path the real socket uses, and any error the server logs while handling one fails the call. Helpers keep the fake API in step (`FriendAddAsync` also makes them a friend). |
| `FakeDesktop` (`app.ConnectDesktopAsync`) | The PC's agent on `/1/ws`: ships parsed game log lines (`GameLog.*` builders), reports the game running, receives and completes actions. |
| `LiveClient` (`app.ConnectLiveAsync`) | A browser's live connection on `/1/ws`. `WaitForAsync<T>(match)` awaits a `ServerEvent` payload; `AssertNoneAsync<T>` proves one did not come. |
| `ScenarioClock` (`app.Time`) | The server's `TimeProvider`: wall clock plus an offset the test moves with `Advance`. |
| `SyncTracker` (`app.Syncs`) | Counts friend and full syncs. A login through `app.Api` returns only after the full sync it starts in the background has finished, so tests never race it. |
| `FakeWebhookReceiver` (`app.Webhooks`) | Where the owner's webhooks end: the handler behind the server's `webhooks` HTTP client and its name resolver. Records every POST (`Received`, `WaitForEventAsync`), answers 204 unless `AnswerNext` says otherwise, and resolves every host name to a public documentation address unless `Resolve(host, addresses)` points it elsewhere. |
| `CapturedLogs` (`app.Logs`) | Everything the server logged. `VRCX_TEST_LOG=1` echoes it to the console. |

```csharp
[Test]
public async Task A_friend_going_offline_is_held_until_the_delay_passes()
{
    await using var app = await VrcxScenario.StartAsync();
    var alice = app.Vrchat.Friend("usr_alice", "Alice");
    await app.LoginAsync();                       // POST /1/accounts/login, and its initial sync
    await app.Pipeline.FriendOnlineAsync(alice, "wrld_x:1~region(eu)");
    await using var live = await app.ConnectLiveAsync();

    await app.Pipeline.FriendOfflineAsync(alice);
    await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(0);
    await live.AssertNoneAsync<PresenceChanged>();

    app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
    await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
    var offline = await live.WaitForAsync<PresenceChanged>(p => p.UserId == alice.Id);
    await Assert.That(offline.State).IsEqualTo("offline");
}
```

Other things a scenario can do: `app.Api` (an authenticated `HttpClient` for `/1/...`),
`app.CreateDbContext()` to arrange or inspect rows, `app.RestartAsync()` (a new server process
over the same database, Redis and fake VRChat), `ScenarioOptions.ConfigureServices` to replace
a service, `ScenarioOptions.KestrelPort` for a real socket, and `ScenarioOptions.EnableMcp` with
`app.ConnectMcpAsync()` for an MCP client on `/1/mcp` (the SDK's `McpClient`, token as a Bearer header),
and `app.Sql` to count the SQL round trips a flow makes:

```csharp
var trips = await app.Sql.CountAsync(() => app.Jobs.FriendSyncAsync());
await Assert.That(trips).IsLessThanOrEqualTo(16).Because(app.Sql.Describe());
```

The notification router's loop is a hosted service too, so a scenario runs it by hand:
`await app.Jobs.NotificationsAsync()` decides and delivers everything published since the last
pass and returns what went where. The PC's side is `pc.NextNotificationAsync()` and
`pc.NextWristFeedAsync()`, a page's is `live.WaitForAsync<BrowserNotification>()`, and the
webhook's is `app.Webhooks`. Call it once after `LoginAsync` when a test's own pass should hold
only what the test did.

For something the server finishes in the background with no event to await, poll with
`VrcxScenario.EventuallyAsync(() => condition)` (or `(read, ready)` to get the value back) instead
of a loop of your own; it gives up after 10 seconds and leaves the failure to the test's assertion.

`QueryCountTests` bounds the syncs and game-log batches this way, and `VrchatRequestBudgetTests`
pins how often flows call VRChat (`app.Vrchat.CountOf`, `AssertNotCalled`).

Every test starts its own scenario with `await using`; tests never share a host, a database or a
fake VRChat.

## Running

```sh
cd server
dotnet test VRCXBackend.slnx                      # everything (Docker must be running)
dotnet test --project API.IntegrationTests --treenode-filter "/*/*/*/*[Category=Regression]"
dotnet test --project API.IntegrationTests --treenode-filter "/*/*/*/*[Upstream=vrcx-team/VRCX#1228]"
dotnet test --project API.IntegrationTests --treenode-filter "/*/*/McpTests/*" --list-tests   # one class, listed
```

The browser tests in `client/e2e` run the built client against `server/Testing.E2EHost`, which
is one scenario on port 5299 with a seeded account (`usr_e2e_me`, friends Alice, Bob, Carol)
and a control API on 5298 (`POST /friends/{id}/online`, `/friends/{id}/offline`,
`/notifications/friend-request?from=&name=`, `/pipeline` with a raw frame):

```sh
cd client
pnpm exec playwright install chromium             # once
pnpm run test:e2e                                 # builds, starts both servers, runs the tests
```

## Turning an upstream issue or PR into a test

Every closed issue and PR of vrcx-team/VRCX is accounted for in a ledger that lives in the repo
and is checked in CI (`repo.yml`, job `upstream-ledger`):

- `upstream-items.json` lists them all: number, issue or PR, how upstream closed it (completed,
  not planned, duplicate, merged, unmerged), the title, and for a merged PR the issues its body
  says it fixes. Titles only; never copy bodies, comments or diffs into the repo.
- An item is accounted for when a test carries its tag (step 4), when it has an entry in
  `API.IntegrationTests/Regressions/NotApplicable.cs`, when upstream closed it without a change
  (not planned, duplicate, a PR never merged), or when it is a merged PR and an issue it fixes
  (or the other way round) where one of the two is tested.
- `upstream-untriaged.txt` is the ratchet of the rest. CI fails when an item is untriaged and not
  on it (a new upstream item, or a tag that went away), and when an item on it has since been
  accounted for. It only ever shrinks.

```sh
python -I server/Testing/upstream-coverage.py                    # coverage: accounted for / to account for
python -I server/Testing/upstream-coverage.py --todo 20 --grep friend   # untriaged, oldest first
python -I server/Testing/upstream-coverage.py --item 1455        # where one item is tested, or why not
python -I server/Testing/upstream-coverage.py --shrink           # after tagging: drop it from the ratchet
python -I server/Testing/upstream-coverage.py --check            # what CI runs
python -I server/Testing/upstream-coverage.py --refresh          # re-read upstream's closed items (gh)
```

A refresh brings in items upstream closed since the last one; `--check` then fails until each has
a test or a not-applicable entry. Read an item's body and comments with
`gh issue view <n> -R vrcx-team/VRCX --comments` (or `gh pr view` / `gh pr diff`).

1. **Pick one.** `--todo 20 --grep friend` lists items with neither a test nor a not-applicable
   entry.
2. **Read it.** The issue body and comments say what users saw. For a PR, `gh pr diff` shows
   what the fix changed, which is usually the clearest statement of the expected behaviour.
   Then find where the port does the same thing (`server/Common/Services/...` for ingestion
   and stores, `server/API/Controller/...` for endpoints, `client/src` for UI).
3. **Decide whether it applies.** It does not when the behaviour lives entirely in:
   - the PC's agent (`agent/`: game log parsing, launching VRChat, Discord presence, screenshots
     on disk, the VR overlay). Log-line parsing regressions belong in the agent's own tests;
     the server side starts at a parsed `LogEntry`, so test what the server does with it;
   - the original's Electron/CEF shell, installer or updater;
   - pure UI with no server behaviour (a Playwright test in `client/e2e` if worth it);
   - a question, a duplicate, or a feature the port deliberately dropped.

   When the agent's or the web client's own tests can cover it (a log line the parser gets
   wrong, logic in a client module), write that test instead (step 4) and leave it out of the
   ledger. Otherwise record it in `server/API.IntegrationTests/Regressions/NotApplicable.cs` with
   a short reason using one of the prefixes there. `LedgerTests` checks the ledger stays
   consistent: nothing in it may also carry a server tag.
4. **Write the test** in `server/API.IntegrationTests/Regressions/`, in the file for its area
   (`FriendRegressions.cs`, `NotificationRegressions.cs`, `GameLogRegressions.cs`, or a new
   `<Area>Regressions.cs` with `[Category("Regression")]` on the class).
   - Name: `Issue_1234_<what must hold>` or `Pr_1234_<what must hold>`, in words, for example
     `Issue_1228_a_friend_changing_their_name_is_a_name_change_not_an_unfriend`.
   - Tag it `[Test, Issue(1234)]` (add `Pr(n)` too when a PR fixed that issue).
   - One line of comment: what users saw, in your own words.
   - Arrange with the fakes, act the way VRChat, the agent or the browser would (a pipeline
     frame, a game log line, an API call), and assert on what a user would see: the API's
     response, a live event, or a row. Assert on the calls made to VRChat with
     `app.Vrchat.AssertCalled` / `AssertNotCalled` / `Bodies`.
   - Reproduce the original's trigger, not only the fixed code path: if the bug came from
     ordering (a restart, a refresh, a sync after a pipeline event), do those steps.
   - Outside `Regressions/` (a feature's own test class) the same holds: `[Test, Regressions.Issue(1234)]`
     and the `Issue_1234_` name. `server/Common.Tests` has its own `Issue`/`Pr` attributes
     (`Upstream.cs`) and the same naming check. A comment alone ("Upstream issue 1234") is not counted.
   - **Web client** (vitest, `client/src/**/*.test.ts`, or Playwright, `client/e2e/*.test.ts`): a `describe`, `test` or `it` title that starts
     with `upstream #1234`, then what must hold, for example
     `test('upstream #1610 private to bottom puts private locations last', ...)`. Several items:
     `upstream #1611 #1758 ...`. Issues and PRs share GitHub's numbers, so `#n` names either.
   - **Agent** (Rust, `agent/src/**/*.rs` or `agent/tests/`): the test function is named `upstream_1234_<what must hold>`
     (`upstream_1611_1758_...` for several), for example
     `fn upstream_1020_names_with_zero_width_or_combining_characters_split_at_the_last_paren()`.

   `upstream-coverage.py` counts all three. Then run `--shrink` so the item leaves the ratchet.
5. **Run it.** If it fails because the port has the bug, keep the test, mark it
   `[Skip("Bug: <one line>, see <file>")]` and report it. Do not change production code from a
   regression test change. If it fails because the fake does not model something, extend the
   fake (`FakeVrchatApi` or the fixtures); model VRChat's real response shape, taken from
   `server/Vrchat/Models` and the original's code, not what makes the test pass.

### Time

`app.Time` drives what reads the server's `TimeProvider`: the pipeline ingestor, the fake
desktop's log timestamps, the fake VRChat's notification times, and
`app.Jobs.SweepPendingPresenceAsync()`. Code that reads `DateTimeOffset.UtcNow` directly (most
controllers and the sync service, for now) sees only the wall clock, which the scenario clock
also follows, so both agree until a test calls `Advance`. After that, rows written by the
clock-aware parts are ahead of the rest. Tests that compare times across both kinds of code
should do so before advancing.

### Fake VRChat state

`app.Vrchat` starts empty. `LoginAsync` creates `usr_me` (or use `SetMe` first to pick the id
and name). Fixture builders (`FakeUser`, `FakeWorld`, `FakeGroup`, `FakeInstance`,
`FakeNotification`, ...) are mutable JSON with fluent setters; mutate one and the fake's
answers change with it. For a one-off answer use `app.Vrchat.Json(path, json)`,
`Fail(method, path, status, message)` or `On(method, path, handler)`; those win over the model,
newest first.

## Not covered yet

- Hosted services (Pipeline socket loop, presence partitions, profile and stub refresh,
  auto-status) are off; `app.Jobs` runs the ones tests need. Add a job there when a test needs
  another.
- The avatar search providers (`Search.cs`) call user-configured URLs with their own
  `HttpClient`; no test configures one, and none may.
- VRChat's rate limiting and 2FA variants beyond TOTP and email are not modelled.
