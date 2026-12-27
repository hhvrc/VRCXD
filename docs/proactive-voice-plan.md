# Proactive voice plan

> Historical proposal. See [the current assistant architecture](assistant-architecture.md) for supported features and setup.

The shipped subset uses recurring friend selections in notification settings, one
account-wide cooldown and desktop delivery. The separate table, one-shot rules,
voice registration and MCP changes below are proposals only.
"Proactive voice" means the PC says something the user did not just ask for: "Alex has logged
in", "Sam has invited you to The Black Cat". It must work with no browser open, stay off until
asked for, and never become a second notification system.

## Review decisions for the first implementation

Keep existing notification routing as the default. Offer explicit PC delivery for a
watch so an open tab cannot silently take ownership. Store rules per account in a
dedicated table. Start with the settings UI and require a confirmed save before a
voice response can promise an alert. Clear pending speech on account or room loss,
serialize native speech and Heart playback, and suppress wake detection during both.
A PC delivery acknowledgement means accepted for playback. It cannot prove the
user heard the line.

## Summary

1. **The transport already exists.** The `tts` notification channel is decided on the server and
   spoken by the agent with no page open. The missing parts are registration per person, the
   rules that keep speech tolerable, quiet hours and a local veto on the PC.
2. **Smallest useful feature: watches.** A watch is "speak when this person does this", optionally
   only the next time. It is an extra way through the existing `tts` channel, not a new channel,
   not a new message and not a new decision maker.
3. **No model, no worker, no VRChat request** is involved in version 1. The words are fixed
   templates rendered by `NotificationDecider`. The speech worker and Heart come later, as a
   voice only.
4. **One proto change at most** (none is required for version 1). One new table, one new small
   REST surface, two pure rules in the decider, one agent toggle and one agent speech gate.

## What exists today

Read in the working tree on `develop` (it has uncommitted voice work; line numbers may move).

| Piece | Where | What it does |
| --- | --- | --- |
| Decision | `server/Common/Features/Notifications/Routing/NotificationDecider.cs` | `tts` is one of the silenced channels: scope per kind (Off, VIP, Friends, Everyone), the When-to-play condition `NotificationTts` (default `Never`), Do Not Disturb, the once-only map and the one-minute freshness. `Render` builds `NotificationMessage.Speech`, with the memo nickname when `NotificationTtsNickName` is on. |
| Per-channel favorites | `NotificationSettings.FavoriteGroups["tts"]` | A favorite group of its own can be what VIP means for speech. It is the only per-person control today. |
| Delivery to the PC | `NotificationRouter.cs`, around the `ShowNotification` it builds | `Speech` is filled only when the PC is assigned to the account, advertises `CAPABILITY_SPEECH`, and no open page owns the account's audio (`DesktopClients.BrowserPlaysAudio`, from `BrowserDelivery.audio`). A secondary game never gets speech. Otherwise the line goes to open pages as `BrowserNotification.speech`. One event is spoken in one place. |
| Speaking | `agent/src/actions/notify.rs` (`speak`, `show`) | SAPI through PowerShell on Windows (literal text, 32-bit voices too), `spd-say` on Linux, 30 seconds at most, one line at a time behind a mutex, on the default output device. |
| Voice replies | `agent/src/voice/speech.rs` | A reply to a voice turn uses the same `notify::speak`, or Heart audio through `notify::play`, which is not behind that mutex. |
| Do Not Disturb by voice | `agent/src/voice/commands.rs`, `server/Common/Features/Voice/VoiceCommands.cs` | "do not disturb" and "turn off do not disturb" already reach the account's settings. |
| Tests | `NotificationRouterTests` (the speech cases near the `notificationTts = "Always"` ones) | Speech with and without a toast, the browser owning audio, a secondary game staying silent, `favoriteGroups.tts`. |

Two things to correct on the way, both documentation: the root `AGENTS.md` still says "the agent
has no speech yet", and `NotificationSettings.NotificationAlarmVolume` is described as the page's
volume although the agent uses it too.

### What is missing

- **Registration.** "Tell me when Alex comes online" can only be approximated: make a local
  favorite group, point `favoriteGroups.tts` at it, set Online to VIP for speech. That is per
  group and not per kind per person, never one-shot, and nobody will find it.
- **Speech is not a toast.** A toast that repeats is ignored; a voice that repeats is turned off.
  Nothing stops a friend whose connection flaps from being announced every time, and a burst of
  joins is queued on the agent and spoken long after it happened.
- **No hours of the day.** Do Not Disturb is manual or follows the busy status.
- **The PC has no say.** The server can make any assigned PC with the capability talk. The
  microphone has a tray switch; the loudspeaker has none.
- **Speech and listening do not know of each other.** I found nothing that holds a notification
  back while a voice turn is running, or keeps the wake detector from hearing the PC's own voice.
  This needs checking on a real PC before any of this is turned on by default anywhere.

## Version 1: watches

### The rule

A watch belongs to one account and names one user and one or more kinds:

```
watch = { id, accountId, userId, kinds[], once, createdAt, expiresAt? }
```

Its meaning is a single sentence: **for this user and these kinds, the speech channel's scope
passes, whatever the Text to Speech column says.** Everything after the scope stays as it is: the
When-to-play condition, Do Not Disturb, quiet hours, the freshness minute, the once-only map, the
rendering, and the choice between the PC and an open page. A watch cannot speak when
`NotificationTts` is `Never`.

This is option A of three:

- **A, an override on `tts` (chosen).** About one line in `ScopePasses` and one fact in
  `NotificationContext`. The filter table, the settings dialogs and both table tests are untouched.
- B, a tenth channel `voice` with its own column. Rejected: it duplicates `tts` and its settings,
  grows `notification-kinds.json` and both dialogs, and leaves two channels that speak.
- C, the paired assistant watches events and composes remarks. Rejected for now: it moves a
  notification decision off the server, puts a model and a second service in the path of every
  friend event, and sends names to wherever the worker's model runs.

### Event semantics

Watchable kinds in version 1, each a kind the decider already knows. The list goes into
`server/Common/Protos/notification-kinds.json` as a `watchable` array so the server and the
client are both held to it.

| The user says | Kind | Source | Notes |
| --- | --- | --- | --- |
| comes online | `Online` | feed | As the original's feed defines it. Spoken with the world when it is known and not private. |
| changes world | `GPS` | feed | Not spoken for a move to a private instance, whatever `HidePrivateFromFeed` says: a watch never says "is in Private". |
| joins my instance | `OnPlayerJoined` | game log | Needs the PC's game log, which a speaking PC has. The 30-second quiet after entering an instance still applies, so the people already there are not read out. |
| invites me | `invite` | notification | Only matters when the column has invites Off or VIP; the default column may already speak them. |

"Joins" is two different events and the UI must not blur them: a friend arriving where I am
(`OnPlayerJoined`) and a friend going somewhere (`GPS`).

Rules that are the watch's own (VRCXD's, the original has none):

- **Cooldown.** Speech that only a watch let through is spoken at most once in 5 minutes per kind
  and user. Kept in the router's `AccountState`, handed to the decider as a fact
  (`LastWatchSpokenAt`). Lost on a restart, which is harmless. Speech the column lets through
  keeps the original's behaviour.
- **Fixed words.** A watch-only line is name plus fixed phrase plus world name. The text a sender
  wrote with an invite is not read aloud for a watch-only line: it is someone else's words in the
  user's room. (The column's own invite speech keeps the original's text.)
- **One-shot.** A `once` watch is deleted when its line was actually handed to a speaker: the
  agent accepted the `ShowNotification`, or a page that owns audio was sent it. Held back by Do
  Not Disturb, quiet hours, the condition or a PC that is off, it stays armed. One `DELETE` per
  batch, never per event.
- **Expiry.** A `once` watch expires after 7 days. A voice saying "Alex has logged in" three
  months after it was asked for is a surprise, not a feature. Standing watches do not expire.
- **Late is never.** Nothing is queued for a PC that is not connected. The freshness minute
  already drops what is old after a reconnect or a server restart.
- **Limits.** 100 watches per account, 4 kinds per watch, one watch per user (adding again
  replaces). They go into `server/Common/Protos/vrchat-limits.json`, which both limit tests read.

### Storage and API

A table, `notification_watches`, not a list inside `accounts.notification_settings`. The settings
are saved whole by `PUT`, so a page holding an older copy would bring back a watch the router just
consumed; and consuming one would be a read-modify-write of the account row racing the settings
dialog. A row deleted by id has neither problem. (Do Not Disturb's on/off state solved the same
problem by being left out of `PUT`; a list of rows is cleaner as rows.) Use the skill
`add-ef-migration`, and check how the SQLite local mode of `59aa1371` takes a new table.

- Feature folder: `server/Common/Features/Notifications/Watches/` with `WatchQueries`,
  `WatchWriter` and the record. It is not a live topic in version 1.
- `GET /1/accounts/{id}/notification-watches`, `PUT .../{userId}` (create or replace),
  `DELETE .../{userId}`. Thin controller, `[ExistingAccount]`, `Result<T>`.
- The router reads the watches of a batch in one query: `account_id IN (accounts) AND user_id IN
  (the batch's users)`. `QueryCountTests` gets that one round trip added to its bound and a case
  showing it does not grow with players or with watches.
- No MCP tool. Creating a watch is a write, and MCP v1 writes only memos. A read-only list can
  come with the scoped tokens of `docs/assistant-mcp-plan.md`, not before: who someone watches is
  private.

### Quiet hours

`NotificationSettings.QuietHours = { enabled, from: "23:00", to: "08:00", timeZone }`, the zone an
IANA name as `StatusAutomation.TimeZone` is. A pure function in the decider beside
`DoNotDisturb`, asked with `context.Now`.

- It silences what makes sound: `tts` and `alarm`. Toasts, overlays, the wrist and the webhook go
  on. Do Not Disturb stays the switch for everything.
- `from` later than `to` wraps midnight. Equal times mean off. An unknown zone is refused on save.
- The Send Test Notification button goes past it, as it goes past Do Not Disturb.
- It lives in the settings JSON, so no migration. `PUT` validates it; the import from a browser
  never has it.

The gates on a spoken line, in order, after this change:

1. the scope (the column, or a watch),
2. `NotificationTts` (Never, Inside VR, Game Running, ...),
3. Do Not Disturb: turned on, or the busy status when followed,
4. quiet hours,
5. the watch cooldown, the once-only map, the freshness minute,
6. the PC: assigned to the account, has the speech capability, no page owns audio.

### Opt-in and the PC's veto

- Nothing speaks by default: `NotificationTts` defaults to `Never` and there are no watches.
- Adding the first watch while speech is `Never` does not turn it on. The client says so and
  offers the When-to-play choice in place, with "Inside VR" suggested (see Audio).
- **New on the agent: a tray switch "Spoken notifications".** Off, the agent does not advertise
  `CAPABILITY_SPEECH`, so the server sends it no speech at all; no proto change. It is kept
  across restarts like the microphone switch. The server can never turn it on. This is the same
  promise `docs/voice.md` makes for the microphone, applied to the loudspeaker.
- A PC nobody is assigned to never speaks, and a second game on the PC never does. Both hold
  today and both have tests; keep them.

### Registration UX

Web client, version 1:

- **On a person** (the user dialog's menu and the friend list's context menu): "Announce…" opens
  four checkboxes (comes online, changes world, joins my instance, invites me) and "only the next
  time". A person with a watch shows a small speaker mark there.
- **Settings → Notifications → Text to speech**: the list of watches with who, what, once or
  standing, and remove; the quiet hours fields; and a line that says why nothing will be heard
  when that is the case (speech is Never, Do Not Disturb is on, quiet hours now, no PC with
  speech connected and no page playing audio).
- The existing TTS test box speaks in the page. Add "Test on the PC", which sends the existing
  forced test event so the route through the agent is heard.
- Logic goes in `client/src/lib/notifications/` beside `noty.ts` (labels, the "why silent" rule,
  validation against the limits table), components stay thin. Strings through the skill
  `client-i18n-string`; these have no upstream key.

Voice, version 2 (after version 1 has been lived with):

- "tell me when Alex comes online", "tell me next time Alex is on", "stop telling me about Alex",
  "what are you watching". Matched locally like the other fixed phrases; the name resolved by the
  existing friend discovery (`discoverNames`); sent as a new `VoiceCommands` action beside
  `dndOn`. A name a model suggested needs the spoken confirmation that rule already demands.
- The agent reads back what was registered ("I'll tell you the next time Alex comes online"). A
  spoken watch is `once` unless the user says "every time".
- "Quiet" or "not now" during a line stops it and starts Do Not Disturb for an hour. Optional.

### Audio on the desktop and in VR

- **Device.** Speech plays on the default output device. With SteamVR set to switch audio to the
  headset, that is the headset; otherwise it is the desktop speakers. Version 1 documents this
  and adds no device setting. A chosen output device is PC-local (it belongs in `voice.json`
  beside the microphone) and needs real playback code instead of SAPI's default; later.
- **Bleed into VRChat.** From loudspeakers, a friend's name goes into the VRChat microphone and
  to everyone in the instance. `docs/voice.md` gets a warning, and the suggested condition for a
  first watch is "Inside VR", where the sound is in the headset.
- **One mouth.** Put every sound the agent makes on purpose behind one gate in the agent: the
  SAPI line, Heart audio and the reply to a voice turn. Today `notify::play` is outside the
  mutex `notify::speak` holds, so a Heart reply and a notification can overlap.
- **Do not interrupt a conversation.** While a voice turn runs (from the wake word or push to
  talk until its reply has been spoken), a notification's speech waits, and is dropped if it has
  waited 10 seconds. This is mechanics on the PC, not a decision about what to notify.
- **Do not hear yourself.** While the agent speaks, the wake detector must not fire on it and an
  open follow-up window ("listen for a reply") must not take the announcement as the answer.
  Verify what happens today first; if it does fire, suspend detection for the length of the line.
- **A burst.** The agent's queue is unbounded and each line may take 30 seconds. Bound it to 3
  waiting lines, dropping the oldest with a log line. Optionally the router also caps the spoken
  lines of one account in one batch and ends with "and 5 more". Both change how the existing
  column behaves for people who speak every join; see Decisions.
- **Alarm and speech** for the same event already overlap (the alarm starts, the line is spoken
  over it). Leave it; note it.
- **Voice.** SAPI or Speech Dispatcher with `DesktopVoice`, as now. Heart is not used for
  notifications in version 1: it would send every announced name to the worker.

## Coexistence with the other channels

- A watch changes the scope of `tts` only. The toast, the overlays, the wrist feed and the webhook
  for the same event are decided by their own columns exactly as before. A user who wants the
  toast too sets the column.
- An open page that owns audio still gets the line instead of the PC, in the browser's voice.
  Closing the page hands audio back to the PC, as now.
- `NotificationDecision` gains nothing visible to the channels. The router needs to know that a
  watch let the line through (to consume it, to apply the cooldown, to choose the fixed words),
  so the decision carries the watch's id or null.
- The decider stays one function with no IO. The watch, the cooldown time and the quiet hours
  are settings and context facts the router read for the batch.
- No `ServerEvent`, no topic and no client decision logic is added. No new `HttpClient`, no
  VRChat call: `VrchatRequestBudgetTests` should say so for a batch that fires watches.

## Privacy

- Nothing new leaves the server or the PC. The agent receives what `ShowNotification` already
  carries. No audio is recorded and no model is asked.
- What is spoken is heard by whoever is in the room, and possibly in the instance. That is the
  real exposure of this feature; the mitigations are the condition, quiet hours, the PC's switch,
  fixed words for watches and never naming a private location.
- The list of watches says who the user cares about. It is returned only by its own endpoint,
  never put in a webhook, never logged by name (ids and counts only), and kept out of the scoped
  assistant tools until someone decides otherwise.
- Display names and world names are other people's text. SAPI is given literal text through the
  environment (`SVSFIsNotXML`), and `spd-say` gets it after `--`; keep both. Cap a spoken line at
  200 characters on the server.
- Watching asks VRChat nothing more about the watched person than tracking already does.

## Work, in order

Each step is one commit with its tests and, where users would notice, a change file.

1. **Agent: one speech gate and the tray switch.** The gate around `speak` and `play`, waiting
   on a voice turn, the bounded queue, the capability following the switch. Useful for today's
   `tts` channel on its own.
2. **Server: quiet hours.** The setting, validation, the decider rule, the client fields.
3. **Server: watches.** The table and migration, the feature folder, the endpoints, the decider
   override, the cooldown, the fixed words, one-shot consumption, expiry (dropped lazily on read
   and by an existing cleanup job if one fits; no new job for this alone).
4. **Client: registration.** The person menu, the settings list, the "why silent" line, "Test on
   the PC".
5. **Docs.** `docs/voice.md` (a section on spoken notifications and the bleed warning), the
   server and agent READMEs, the stale sentence in `AGENTS.md`.
6. **Later, separately: voice registration** (version 2 above).

## Tests

Server, pure (`Common.Tests`, beside the decider's tests):

- a watch passes the `tts` scope when the column is Off, and only for its user and kinds;
- it does not pass when `NotificationTts` is Never, under Do Not Disturb, in quiet hours, or when
  the event is over a minute old; a forced test passes all of those;
- quiet hours: inside, outside, wrapping midnight, equal times, a zone with a DST change on both
  of its nights, alarm silenced and toast not;
- the cooldown holds a second Online within 5 minutes and not after it, and never holds a line
  the column let through;
- a watch-only invite line has no sender text; a `GPS` to a private instance is not spoken;
- the `watchable` list of `notification-kinds.json` equals the server's.

Server, integration (`NotificationRouterTests`, `VrcxScenario`, `app.Time`):

- no page open, an assigned agent with the speech capability: a watched friend's Online arrives
  as `ShowNotification.Speech`, with nothing shown when only speech passes;
- the agent without the capability and no page: nothing spoken, the `once` watch still there;
- a page owning audio gets the line and the PC does not; a secondary game gets none;
- a `once` watch is gone after delivery, still there after Do Not Disturb held it, and fires on
  the next occasion; an expired one never fires;
- the watch endpoints: validation, the limits, replace on the same user, an unknown account;
- `QueryCountTests`: a batch of many events with many watches costs the same round trips as a
  small one; `VrchatRequestBudgetTests`: none to VRChat;
- `VrchatLimitsTableTests` and the pending-model-changes check pass.

Client: vitest for the labels, the "why silent" rule and the limits (`vrchat-limits.test.ts`,
`notification-kinds.test.ts`); one Playwright flow that adds a watch from a person and sees it
in settings.

Agent (`#[cfg(test)]` beside the code): the capability list with the switch on and off; the gate
orders a notification after a voice turn and drops one that waited too long; the queue bound;
the existing 32-bit voice and chime tests still pass. The audio itself cannot be asserted in CI;
the commit says what was checked by ear on Windows and what was not checked on Linux.

None of this ports upstream behaviour, so the ledger in `upstream/` is not touched.

## Evolution

- **More to watch:** `Offline`, `Status`, `requestInvite`; then conditions on a watch (only when
  the instance is one I could join, only in this world, only while my game runs).
- **Other channels for a watch:** an optional `channels` on the row, so a watch can raise a toast
  or reach the webhook. The override in the decider is already per channel.
- **Things that are not a person:** a group event starting, a favorite world filling up. The rule
  shape (`subject`, `kinds`) allows it; the kinds must exist in the filter table first.
- **Heart as the voice:** the server still writes the words; the agent asks the worker for audio
  only when the PC opted in, and falls back to SAPI on any failure or delay over a second.
- **A catch-up on game start:** "while you were away, Alex and Sam came online", one line,
  decided by the router from stored rows. Only if the one-minute rule proves too strict.
- **Suggestions from the assistant** ("Alex is in a public world, say join Alex to go"): the
  server emits a typed event with facts, the assistant phrases it, and any action still goes
  through the PC's command validation. This is the first step that needs a model and should wait
  for the scoped credentials.
- **A topic for watches** if the list ever needs to be live across pages; ask the owner first.

## Decisions for the owner

1. **A table or the settings JSON for watches.** The plan says a table, for one-shot
   consumption without races. JSON avoids the migration at the cost of that race.
2. **Bounding the agent's speech queue and capping a batch.** It protects every user from a
   spoken backlog but departs from the original, which queues every line. Alternative: apply
   both only to watch lines.
3. **Whether quiet hours also silence the alarm.** The plan says yes (the word is "quiet"). The
   queue-ready alarm at 03:00 is the case to think about.
4. **Whether the cooldown should be a setting.** The plan says a constant of 5 minutes.
5. **Version 1 without `invite`.** Three kinds are enough to prove the shape if the fixed-words
   rule for invites is felt to be one rule too many.

## Not verified

Read, not run: no test, build, agent or headset was used. Specifically unchecked are whether the
wake detector reacts to the agent's own speech, how SQLite local mode takes a new table, what
the default `tts` column speaks out of the box, and whether SteamVR's audio switch moves SAPI
output on the owner's PC.
