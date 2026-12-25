# Desktop integration and UI parity audit

Reviewed VRCXD `5fded3f8` against bundled VRCX `d3a4de58` on December 25, 2026.
This review covers account switching, settings, desktop launch commands, notifications,
the tray, IPC and app shutdown. It checks source and automated behavior. It does not
establish visual fidelity or delivery on a live headset, Linux desktop or VRChat account.
Paths below are relative to the repository root.

## Implementation update

The findings below describe the original failures. The follow-up adds owner-scoped settings
queues, rollback, a single-use launch confirmation, Windows package activation tracking,
per-account browser playback and bounded helper checks. The agent can play speech and a
default chime without a browser. The next pass adds optional server copies of alarm audio,
repeat and native voice selection. Windows and Linux tray hosts show the account's
unread activity even after the last tab closes. The tray menu can stop a repeating alarm.
Windows pipe readiness is shown in Advanced settings and agent status.

The Windows Store app test now checks the PID returned by activation and its creation
time. Desktop integration tests use simulated processes and clients. A real Store app,
voice, headset and Linux tray still need device-level verification.

## Fix account isolation first

**1. An old response can copy settings into a different account. Reproduced.**
In `client/src/lib/settings/account-settings.svelte.ts` (`load`, `loadFriendGroups`,
`save`, `testYouTubeKey`), the shared state outlives the selected account. Settings →
System → Use here changes the owner. A new load starts, but earlier reads and writes
can still replace the displayed state. Saves send the whole form to the current owner.

With fake accounts, hold A's GET, finish B's GET, then release A's. Editing a switch
on B sent A's test key in B's PUT. This can also affect PC preferences. In Media,
`setUgcFolder` awaits a picker on one PC and saves to the then-current owner.
That picker path was identified by inspection.

Clear the old form and group options immediately. Bind each operation to the initiating
account and a load generation, including validation and picker callbacks. Reject
stale completions even in A → B → A. Cover delayed successes, errors and logout.
Use `client/src/lib/__tests__/desktop-refresh.test.ts` as the precedent.

**2. Notification settings can cross accounts. Reproduced.**
In `client/src/lib/notifications/noty.svelte.ts`, `load` can install an old view and
`save` resolves the account and settings when a queued write runs. Holding A's first
PUT, queuing another edit, loading B and releasing the PUT sent the second request to B.
The probe demonstrated a misdirected request. It did not establish that the second
request carried A's data. A separate delayed GET installed A's toast preference on B.

Scope the queue, import, Do Not Disturb and responses to their owner. Ensure the pending
count is released even when the view disappears before a queued operation starts.
Test a switch with a stalled PUT and another with an unstored response awaiting import.

## Other reproducible problems

**3. A failed edit can be saved later without another explicit attempt.**
`AccountSettingsState.save` records the error but keeps the optimistic form and
resolves normally. With a failed screenshot-helper PUT followed by a successful,
unrelated edit, the latter sent the failed change again. A successful YouTube key
validation followed by a failed PUT also produced a success toast. Media's
`setCropInstancePrints` can offer to crop old files after a failed settings write.

Serialize saves per owner, separate confirmed values from pending edits and return
an explicit save result. Check that failed changes are rolled back or visibly pending,
that the next unrelated edit excludes them, and that no follow-up action is offered.

**4. Windows can leave a launched Store app running after VRChat exits.**
The ignored regression for upstream #1360 in `agent/src/launcher.rs` fails when run
explicitly with `cargo test --locked upstream_1360 -- --ignored` from `agent/`.
Its synthetic process tree shows Windows activating the app under a service host
after the shortcut process exits. Descendant tracking loses it. Track only an
activation attributable to this launch. Add a negative case for an already running
instance before enabling the test. Never close processes based on name alone.

## UI and desktop findings from source

**5. Confirming a switch-avatar link can leave the command active.**
Compare `legacy/src/coordinators/avatarCoordinator.js` (`selectAvatarWithConfirmation`)
with `client/src/routes/launch/+page.svelte` and
`client/src/lib/components/dialogs/action-dialogs.svelte`. The shared confirm button
calls `run`. The launch callback posts the selection without clearing `confirming`
or setting `busy`. Only clearing the dialog triggers the route's return navigation.
The cancel path clears it. Existing launch-command tests cover parsing.
Add a page test with confirmation enabled, two rapid clicks and a delayed response.
Expect one selection, a closed dialog on success, an actionable failure and no POST on cancel.

**6. One browser tab can suppress another account's speech, alarms and browser toasts.**
`startNoty` takes the origin-wide `vrcx-noty` lock indefinitely and filters events by
the holding tab's selected account. A second tab on a different account cannot acquire
the lock. Without Web Locks every tab listens. The server sends speech and alarms as
`BrowserNotification` events in `NotificationRouter.cs`. Neither plays with all pages
closed. Desktop toasts and overlays have separate delivery paths.

Test two tabs on the same account, two different accounts, changing accounts while
holding the lock and closing the leader. Scope ownership per account and release it on
switch. Treat closed-browser speech and alarms as a separate agent feature. Preserve
server routing and prevent double playback if the agent takes over.

**7. Tray Notification Dot controls the favicon and misses Friend Log changes.**
`legacy/src/stores/ui.js` uses both notification and friend-log menu dots for the tray.
`client/src/lib/nav/nav-dots.ts` already tracks both, but `client/src/routes/+layout.svelte`
uses only `notificationCenter.hasUnseen` for the favicon. The Windows agent's
`agent/src/tray.rs` uses a static icon. The Linux agent has no tray, whereas
`legacy/src-electron/main.js` implements one. Match the two menu signals and label
the browser setting accurately. Test a friend-only change, visiting each page and
turning the option off. Native tray state needs an explicit account and lifetime policy.

**8. Desktop notification helper failures can be silent.**
Both variants of `show_toast` in `agent/src/actions/notify.rs` drop the child after
spawn. PowerShell or notify-send can start and then fail without surfacing the exit
status. Windows uses PowerShell's app identity. Upstream's `AppApiCef.DesktopNotification`
logs errors from showing the toast. Test a helper that starts and exits unsuccessfully,
and one that stalls. Observe completion off the main loop with a timeout and avoid
logging notification content. Helper success alone cannot prove the OS displayed a toast.

## Boundaries and verification

- The Windows pipe name is shared with original VRCX. If another process owns it,
  `agent/src/ipc.rs` retries every minute. The announced IPC capability describes
  platform support, not listener readiness. Verify IPC with one pipe owner before
  attributing missing external events to the parser. See [the pipe contract](desktop-ipc.md).
- The Linux App Launcher section is hidden by both VRCX's `AdvancedTab.vue` and
  VRCXD's `advanced-tab.svelte`, although the agent can launch Linux shortcuts.
  Exposing it would extend upstream behavior.
- Windows agent tests passed 171 cases with one ignored. The isolated ignored test
  failed as described above. The 19 focused client suites passed 255 cases covering
  settings, notifications, alarms, desktop refresh, launch, nav dots, game log,
  shortcuts, screenshots, caches, direct access and status bar behavior.
- Five temporary Vitest probes reproduced the settings behaviors above using mocked
  APIs and synthetic data. They asserted the existing failure modes and were removed.
  Permanent regression tests should assert the corrected outcomes. No deployment,
  live account writes, imports or application changes were part of this audit.
