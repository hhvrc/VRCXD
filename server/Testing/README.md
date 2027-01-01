# VRCX.Testing: the integration test harness

`VRCX.Testing` runs the real server (the `API` host, its controllers, ingestors, stores, Postgres
and Redis) against a fake VRChat. It can also run the server in [local mode](#local-mode) on SQLite.
Every test gets its own world:

| Piece | What it is |
| --- | --- |
| `SharedContainers` | One `postgres:18` and one `redis:8-alpine` container per test run (Testcontainers, so Docker must be running). Each scenario gets a fresh database cloned from a migrated template (`CREATE DATABASE ... TEMPLATE vrcx_template`, a few ms; four identical copies of the template, so four clones can run at once, as Postgres refuses two copies of one template at the same moment) and its own Redis logical database. |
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
a service, `ScenarioOptions.KestrelPort` for a real socket, `ScenarioOptions.EmptyDatabase` for a
first start on a database with no schema (the server migrates it), and `ScenarioOptions.EnableMcp` with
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

## Local mode

`ScenarioOptions.Local` runs the same host on a disposable SQLite profile, with no Docker,
Postgres or Redis:

```csharp
await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
```

The fakes, `app.Jobs`, `app.Api` and `app.CreateDbContext()` work as usual. The profile survives
`app.RestartAsync()` and is deleted with the scenario. `EmptyDatabase` and the `SingleInstance*`
options have no effect: a profile always starts empty, and its lock file makes
`app.StartAnotherServerAsync()` throw an `IOException`. `LocalModeTests` has examples. A feature
with a SQLite branch in its SQL needs a local test besides the Postgres one, including the web
import and comparison of a VRCX database. The import's command line tool is Postgres only.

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
# against local mode, without Docker
VRCXD_E2E_SQLITE=1 pnpm exec playwright test
```

Stop a test host already running on those ports before switching between the two: outside CI
Playwright reuses it.

## Upstream regression tests

Which upstream issues and PRs are tested, and how to triage one, is the ledger's:
`upstream/README.md` at the repository root. This is how a server test for one is written.

- Put it in `API.IntegrationTests/Regressions/`, in the file for its area
  (`FriendRegressions.cs`, `NotificationRegressions.cs`, `GameLogRegressions.cs`, or a new
  `<Area>Regressions.cs` with `[Category("Regression")]` on the class), or in the feature's own
  test class with `[Test, Regressions.Issue(1234)]`. Pure logic goes in `Common.Tests`, which has
  its own `Issue`/`Pr` attributes (`Upstream.cs`).
- Name it `Issue_1234_<what must hold>` or `Pr_1234_<what must hold>`, in words, for example
  `Issue_1228_a_friend_changing_their_name_is_a_name_change_not_an_unfriend`, and tag it
  `[Test, Issue(1234)]` (add `Pr(n)` too when a PR fixed that issue). `LedgerTests` and
  `UpstreamTagTests` check the names.
- One line of comment: what users saw, in your own words.
- Arrange with the fakes, act the way VRChat, the agent or the browser would (a pipeline frame,
  a game log line, an API call), and assert on what a user would see: the API's response, a live
  event, or a row. Assert on the calls made to VRChat with `app.Vrchat.AssertCalled` /
  `AssertNotCalled` / `Bodies`.
- Reproduce the original's trigger, not only the fixed code path: if the bug came from ordering
  (a restart, a refresh, a sync after a pipeline event), do those steps.
- The server side of the game log starts at a parsed `LogEntry`; a log line the parser gets wrong
  is the agent's test.
- If it fails because the port has the bug, keep the test, mark it
  `[Skip("Bug: <one line>, see <file>")]` and report it. Do not change production code from a
  regression test change. If it fails because the fake does not model something, extend the
  fake (`FakeVrchatApi` or the fixtures); model VRChat's real response shape, taken from
  `server/Vrchat/Models` and the original's code, not what makes the test pass.

### Time

`app.Time` drives what reads the server's `TimeProvider`: the pipeline ingestor, the fake
desktop's log timestamps, the fake VRChat's notification times, and
`app.Jobs.SweepPendingPresenceAsync()`, the sync service, the game log ingest and the socket
handler, and the friend, favorite, notification and own-avatar actions. Code that still reads
`DateTimeOffset.UtcNow` directly sees only the wall clock, which the scenario clock
also follows, so both agree until a test calls `Advance`. After that, rows written by the
clock-aware parts are ahead of the rest. Tests that compare times across both kinds of code
should do so before advancing.

### Fake VRChat state

`app.Vrchat` starts empty. `LoginAsync` creates `usr_me` (or use `SetMe` first to pick the id
and name). Fixture builders (`FakeUser`, `FakeWorld`, `FakeGroup`, `FakeInstance`,
`FakeNotification`, ...) are mutable JSON with fluent setters; mutate one and the fake's
answers change with it. For a one-off answer use `app.Vrchat.Json(path, json)`,
`Fail(method, path, status, message)` or `On(method, path, handler)`; those win over the model,
newest first. `Hold(method, path)` keeps a route's answers back until the test calls `Release()`,
as a slow VRChat would; `await hold.Arrived` and then the recorded requests show what else went
out meanwhile (`OverlappingReadsTests`).

## Not covered yet

- Hosted services (Pipeline socket loop, presence partitions, profile and stub refresh,
  auto-status) are off; `app.Jobs` runs the ones tests need. Add a job there when a test needs
  another.
- The avatar search providers (`Search.cs`) call user-configured URLs with their own
  `HttpClient`; no test configures one, and none may.
- VRChat's rate limiting and 2FA variants beyond TOTP and email are not modelled.
