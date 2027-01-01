# VRCXD agent

A small background program for the PC that runs VRChat. The web client is its main interface.
The tray can open a local voice settings window on demand.
Windows and Linux desktops with a StatusNotifierItem host show a tray icon. Click it to open
the web client. Its menu shows the agent state, opens the logs folder and quits the agent.
The tray dot tracks unread Notifications and Friend Log activity for this PC's account,
including while all tabs are closed. Visit each page or use Mark All Read to clear it.
A Linux session without a tray can still run the agent.

When no browser handles the account's notification audio, the server can ask its assigned PC
to speak and play the selected alarm at the account's volume. Windows uses SAPI, with 64-bit
and 32-bit voices, and SoundPlayer. On Linux, install `spd-say` and `paplay`, then restart the agent. Select an
installed voice by name in Settings → Notifications. Use Copy to server there to play
a custom alarm without a tab. Otherwise the agent plays the default chime. Repeat lasts
up to one minute. Use Stop alarm in the tray or reopen the account to stop it early.
Friends chosen under Spoken friend alerts there are announced on this PC even while a
browser tab is open. They follow Do Not Disturb, the text-to-speech schedule and their
own quiet hours, and need no speech worker or language model.

Windows `vrcxd-agent status` also reports whether the VRCX pipe
is listening or waiting for another program to release it.

- Ships VRChat's logs (`output_log_*.txt`) to the server over its websocket
  (`server/Common/Protos/vrcx_live.proto`), resuming where the server's stored log ends.
  The logs of all VRChat clients running on this PC are followed at once, their lines sent in the
  order of their times, each with its log's name so the server keeps the clients apart. A server
  from before that is sent one log at a time, the second one's once the first one's has ended.
  With several games, the first signed-in account controls Discord, the wrist and headset,
  the VRCX pipe and shared PC actions. Set `preferredGameAccount` to a VRChat user ID to give
  it priority only while its log is active. Set `secondaryGameToasts` to `true` to let other
  running accounts show their enabled desktop notifications too. They cannot take over audio
  or overlays. Restart the agent to pick up changes. Older servers ignore both options.
  An instance is not handed to the running game while another account's game runs too, since either
  could take it; the web client sends a self invite instead. While the game log is turned off for
  every account playing, only sign-ins and exits are sent, so the server knows whose game it is.
- Tells the server whether VRChat runs, so the web client can offer to start it.
- Carries out what the web client asks of this PC: start VRChat, hand it an instance, end a hung
  copy, and write screenshot metadata (rename with the world id, the VRCX `Description` chunk,
  copy to the clipboard). A relaunch after a crash starts the game with the arguments the crashed
  game was started with, read from that game's process and kept on this PC, so it comes back in
  the same VRChat profile (`--profile`) and mode. The profile chosen in the web client's launch
  options stands in place of a `--profile` in this PC's launch arguments, for launches from the web
  client; with none chosen the launch arguments are used as they are. A launch.exe on a network share
  is not started.
  On Linux it starts and hands over through Steam and Proton (below).
- Lets the assigned account browse PNGs under the configured VRChat photos folder in
  Tools → Screenshot Metadata → PC Photos. The browser receives relative paths, sizes
  and modification times. Search reads PNG metadata separately. Opening a photo or
  displaying its grid preview transfers the image through the server in chunks.
  Browsing does not grant the page a writable handle to the PC's files.
- Tells the server what the running or last VRChat was started with, for the web client's launch
  options to show, and that a game started with `--no-vr` runs in desktop mode.
- Runs the original VRCX's named pipe for other programs (the Photon logger, external notifiers,
  tagging tools), as `docs/desktop-ipc.md` describes, and relays what they send to the server.
- Opens `vrcx://` links in the web client's `/launch` page.
- Starts the app launcher's shortcuts with VRChat: those of its folder, and of its `desktop` or `vr`
  folder. When SteamVR comes up within two minutes after VRChat, it starts the `vr` ones then too.
- Updates itself to the version its server runs, while VRChat is closed (Updates, below).

It replaces the Qt desktop app's log shipping and actions, and reads the same settings file, so an
install of that app keeps its settings.

## Use

```powershell
vrcxd-agent setup --server http://server:5280 --token <the server's VRCX__AUTH__TOKEN>
vrcxd-agent install      # start at login, and open vrcx:// links
vrcxd-agent run          # or start it now
vrcxd-agent status       # settings, and what the running agent is doing
```

`setup` changes only the options given; `vrcxd-agent setup --help` lists them (log folder, VRChat
folder and launch arguments, PC name, web client address, `--auto-update`, `--openxr-overlay`). A running agent picks up new settings
within 30 seconds. `uninstall` undoes `install`.

| What | Where |
|---|---|
| Settings | `%APPDATA%\VRCX\client-service.json` if it exists, else `%ProgramData%\VRCX\client-service.json`; `$VRCX_CLIENT_CONFIG` overrides |
| Logs, status | `%LOCALAPPDATA%\VRCXD\logs`, `%LOCALAPPDATA%\VRCXD\status.json` |
| Starts at login | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `VRCXD Agent` |
| `vrcx://` links | `HKCU\Software\Classes\vrcx` |

On Linux the settings are in `$XDG_CONFIG_HOME/vrcx/`, the logs in `$XDG_STATE_HOME/vrcxd/`, and
`install` adds a `systemd --user` unit and a `vrcxd-agent.desktop` handler for `vrcx://` links. The
log folder defaults to Steam's Proton prefix for VRChat, and VRChat's registry is the
`[Software\\VRChat\\VRChat]` section of that prefix's `user.reg` (written only while VRChat is
closed, as wineserver writes the file back while it runs). The app launcher starts `.desktop` files
and executables from its folder, and Steam games from `.desktop` or `.url` shortcuts. The VRCX
named pipe is for programs that run inside Wine, so it stays Windows only.

As the original does on Linux:

- Steam's folder is the first of `~/.local/share/Steam`, the Flatpak Steam's
  (`~/.var/app/com.valvesoftware.Steam/.local/share/Steam`) and `~/.steam/steam` that has a
  `config/libraryfolders.vdf`.
- VRChat is started with `steam -applaunch 438100`, or with the `steam.sh` in Steam's folder when
  `steam` is not on the agent's `PATH`. The VRChat folder setting (`--vrchat-path`) is not used.
- An instance is handed to the running game by VRChat's `launch.exe`, run with `nsenter` inside the
  game's user and mount namespaces (it needs `nsenter` and `bash`). A failure inside that container
  is only in the journal (`journalctl --user -u vrcxd-agent`): the web client is told the instance was handed over.
- SteamVR counts as running while `vrserver`, `monado-service` or a `wivrn-server` runs.

The unit uses `KillMode=process`, so stopping the agent leaves what it started running; run
`vrcxd-agent install` again to update a unit an older version wrote.

`VRCXD_LOG=debug` makes the logs more detailed.

## Avatars, shortcuts and voice

Choose **Set as Safe Avatar** on an avatar or paste its ID in **Settings → Social → Safe Avatar**.
On a live join to a room without an 18+ gate, the server requests that avatar for the account.
This needs the agent and game log. Others may see your old avatar before the request takes effect.
No microphone, speech service or open browser is needed.

[Shortcuts and voice](../docs/voice.md) use a separate file for this PC user. Voice is off by default.
Choose **Voice settings…** in the tray or **VRCXD Voice Settings** in the Windows Start menu.
You can also run `vrcxd-agent voice-setup` to create the example. Quit the agent for the
[command-line training wizard](../docs/voice.md#train-recognition-on-the-pc).
On Windows use the waiting PowerShell command in that section so the shell does not read your answers.

Two newer switches in the settings window are off until you turn them on:

- **Keep account shortcuts in VRCXD** (`serverProfiles`) stores avatar names, outfit presets,
  phrases and suggestion preferences with the account on your server, so your other PCs share them.
  The first save uploads what this PC has. The earlier local files stay on disk, unused. The worker
  token, the microphone settings and every on/off switch stay on this PC. Commands then need the
  server to be reachable. See [Keep shortcuts with your account](../docs/voice.md#keep-shortcuts-with-your-account).
- **Quick in-game controls** (`quickControls`) understands switch names, sliders and numbered choices
  on the worn avatar. You can also take a photo, set eye height, draft a message and open an Invite+ or
  Group+ instance of your home world. A draft is never posted and an instance is never joined for
  you. They need OSC enabled in a single running game. See
  [Wake words and game commands](../docs/voice.md#wake-words-and-game-commands).
- **Local commands** (`localCommands`) and **live editor** (`liveEditor`) are separate opt-ins.
  See [Local commands and the live avatar editor](../docs/voice.md#local-commands-and-the-live-avatar-editor).

| Voice file, beside `voice.json` | Holds |
|---|---|
| `voice.json` | The worker address and token, the switches, the microphone, and each account's commands unless they are kept in VRCXD |
| `voice-trust.json` | An optional private CA for the worker |
| `voice-training.json` | Calibration, and the wizard's corrections for accounts whose commands are local |
| `outfits-<user ID>.json`, `voice-preferences-<user ID>.json` | Saved outfit values and suggestion counts. Left as an unused copy once the account's commands are kept in VRCXD |

Spoken answers about your account and the experimental Hermes option run on the speech worker's
side, not in the agent. [Trust and limits](../docs/voice.md#trust-and-limits) says what they can see.

## VR overlays without SteamVR

On Linux the agent can show its wrist feed and its in-headset notifications through OpenXR when
Monado or WiVRn runs instead of SteamVR
([upstream #1545](https://github.com/vrcx-team/VRCX/issues/1545)). It is off until you turn it on:

```sh
vrcxd-agent setup --openxr-overlay true
```

A running agent follows within 5 seconds of VR running. The overlay switches in the web client's
settings still apply, under their SteamVR names: which overlays show, the hand, and the menu button
or the grip.

- The runtime must be the PC's active OpenXR runtime and offer `XR_EXTX_overlay`, which is a
  provisional extension, and Vulkan. Monado and WiVRn do. The agent joins a runtime that is
  already running. It never starts one, never changes which is active, and puts nothing into the game.
- SteamVR goes first: while `vrserver` runs, the overlays are drawn through it as before.
- Windows needs SteamVR. None of the OpenXR runtimes of SteamVR, Meta (Quest Link), Virtual Desktop,
  Windows Mixed Reality or Varjo lets a second program draw over the game.
- OpenXR does not report batteries, so the wrist has no device row. Whether the headset is worn is
  known only where the runtime has `XR_EXT_user_presence`; without it nobody counts as away.
- The wrist can be called up from Touch, Index, Vive, Windows Mixed Reality and simple
  controllers, and those a runtime presents as one of them. A simple controller has only the
  menu button for it.

If the runtime cannot show overlays, the agent's log says why. Notifications can then go to WayVR
instead, with the WayVR switch in the web client's notification settings; there is no such way for
the wrist feed.

## Custom game log lines

Rules in this PC's settings file turn lines a world writes to VRChat's log into game log events
([upstream #1974](https://github.com/vrcx-team/VRCX/issues/1974)). There are none until you add them.
Use Settings → Advanced in the web client to edit rules and preview sample log lines locally.
Export the rules before leaving the page. The editor does not change the PC configuration.

Add `customLogs` to the file `vrcxd-agent status` names under Settings, beside what is there. Keep it
valid JSON: a file that does not parse is read as an empty one.

```json
{
  "serverAddress": "http://server:5280",
  "customLogs": [
    {
      "world": "wrld_00000000-0000-0000-0000-000000000001",
      "pattern": "Player [#] Dealt (0,100) Damage to [#]",
      "delaySeconds": 5
    }
  ]
}
```

- `world` is the one world the rule works in, by its id. It is required.
- `pattern` is words that stand beside each other anywhere in the line. They match whole and by case.
  `[#]` is any text up to the next space, so it does not match a name with a space in it. `(min,max)`
  is a number from `min` to `max`, both included, written without spaces; decimals and negative
  numbers work. `<color=...>` tags are ignored.
- `delaySeconds` is how long the rule stays quiet after an event, by the log's times: 1 when left
  out, 0 for every line.

The example logs `Custom: Player Ann Dealt 50 Damage to Bob`. The running agent takes changes within
30 seconds. They apply to log lines newer than the last one the server has stored.
`vrcxd-agent status` shows how many rules are in use and what is wrong with the others.

Privacy: the matching happens on this PC. Only the matched words are sent, never the rest of the
line, and rules add nothing of the log or of themselves to the agent's own logs. What `[#]` stood for
is sent, often another player's name, and the server stores it like the rest of the game log. Match
only what you want stored there. Lines the game log already reads keep their own entries and never
match a rule. VRChat does not mark which lines a world wrote, so the agent leaves out those that
start the way VRChat's own are known to, and drops a match that holds a link, a file path, a
location or a word such as `token` or `password`. That is a safety net, not a guarantee.

Limits: 32 rules, 200 characters and four `[#]` in a pattern, one placeholder in a word, and at least
one word of three letters or more without a placeholder. Lines over 4096 bytes are skipped, an event
is cut at 256 characters, and at most 20 events are sent for one second of the log. The first rule
that matches a line decides. Continuation lines, which have no time of their own, are not matched.
Delays start over when the agent restarts or its settings change.

## Updates

The agent runs the version its server runs. A release's server image carries the agents built
from the same tag (`server/README.md`, Agent updates), and when the server's hello names a version
other than the agent's own, newer or older, the agent fetches `GET /1/agent/update` with its
token, downloads the build for its platform and replaces itself:

- Only while VRChat is not running. With the game open it waits, and updates when the game closes.
  It checks again just before the swap, so a game started during the download waits too.
- Only a build signed for that version and platform. CI signs
  `vrcxd-agent-update\n<version>\n<platform>\n<sha256>\n` with an ed25519 key, and the agent
  checks the signature with the public key built into it (`VRCXD_AGENT_UPDATE_KEY` at build time)
  and the download against the SHA-256. Anything that does not verify is refused and the agent
  keeps running; it tries that version again an hour later, or at once when the server's version
  changes.
- The running binary is renamed to `<name>.old`, the new one takes its name, and the agent starts
  it with the same arguments and exits (on Linux it execs it, so the systemd unit keeps running).
  The `.old` file is deleted on the next start.
- A build without the key, which is every build but publish.yml's, never updates; neither does one
  on a platform there are no builds for. `vrcxd-agent setup --auto-update false` turns updates off
  (`disableAutoUpdate` in the settings file), `--auto-update true` back on. `status` says which.

Every step is in the agent's log.

### The signing key (once, for whoever publishes releases)

`agent/scripts/update-key.sh` makes the key pair and prints both halves. Put the private key in the
repository secret `AGENT_SIGNING_KEY` and the public key in the repository variable
`AGENT_UPDATE_PUBLIC_KEY`; publish.yml refuses to release without them. The public key is a
variable rather than a committed file so that local builds stay without one (and so never update),
and a fork that publishes its own releases sets its own pair without a code change. publish.yml
builds the public key into the agents, signs the builds with `agent/scripts/sign-update.sh` in a
job of their own (the only one that sees the secret), checks each signature against the public key,
and copies the builds and signatures into the API image. Keep a copy of the private key offline: a
new pair means agents built with the old public key refuse every update and have to be replaced by
hand once.

## Footprint

One thread for its own work. While VRChat runs it waits on the game's process instead of
checking for it, and reads the log once a second; otherwise it looks for the game every 5
seconds and reads the log every 10. A ping goes to the server every 30 seconds. While the
SteamVR overlay setting is on and SteamVR runs, a second thread joins SteamVR every 100 ms for the
headset's proximity sensor and the device batteries; otherwise that thread sleeps until the settings
or the game change. With the OpenXR overlay it sends the runtime an empty frame every 100 ms, and
frames at the headset's rate only while something shows; the Vulkan driver may add threads of its own. On Windows the notification area icon has a
thread of its own, asleep until the icon is clicked.

## Build and test

```powershell
cargo build --release --locked    # target/release/vrcxd-agent.exe
cargo test --locked
cargo clippy --all-targets --locked -- -D warnings
cargo fmt --check
```

CI runs these on Windows and Linux.

`build.rs` compiles the proto with `protox`, so no `protoc` is needed, and copies OpenVR's
`openvr_api.dll` (or `libopenvr_api.so`) from `assets/` beside the exe, where the agent loads it;
a release ships it the same way. The tests are the Qt app's
parser, watcher and launcher tests, case for case, plus the pipe's framing and JSON mapping and the
screenshot chunk.

### Windows installer

After the release build, use PowerShell 7 with WiX 5 and its matching
`WixToolset.UI.wixext` extension. From `agent/`, run the following with a
three-part MSI version that increases for each build.

```powershell
./scripts/build-msi.ps1 -Version 0.1.4801
```

The script writes the x64 MSI to the repository's `build/` folder and verifies
its embedded files, Start menu shortcut and login entry without installing it.
Pass `-Bin` for a custom Cargo release folder. This is a local packaging step.
The release workflow publishes the standalone agent binaries.

The MSI installs under `%LOCALAPPDATA%\Programs\VRCXD Agent`, registers
`vrcx://` links and replaces the current user's VRCXD Agent login entry.
It leaves settings and the old standalone executable in place. Quit the old
agent before launching the new one from Start, or sign out and back in.
Uninstalling removes the MSI's registrations without restoring previous ones.

## Files

- `src/log_parser.rs`, `src/log_watcher.rs`: log lines to `LogEntry`s, and tailing the files.
- `src/custom_logs.rs`: the user's own game log rules, for lines the parser does not know.
- `src/live.rs`: the server connection, batches and acknowledgements, actions, the game monitor.
- `src/game.rs`, `src/screenshot.rs`, `src/png_chunks.rs`: launching and ending VRChat, and
  screenshot metadata in a PNG's chunks.
- `src/actions/`: the other actions the server relays, one module per family, and which of them
  this agent supports.
- `src/launcher.rs`: the app launcher (shortcuts started with VRChat).
- `src/tray.rs`: the tray icon and menu on Windows and Linux.
- `src/update.rs`: updating itself from the server: when, checking the signature, the swap.
- `src/discord.rs`: Discord Rich Presence, built by the server and shown through Discord's IPC.
- `src/ipc.rs`: the VRCX named pipe.
- `src/vr/`: OpenVR through its C function tables: HMD AFK and the device rows. `src/vr/xr/` is the
  OpenXR overlay on Linux; its test against a running Monado is `--ignored a_running_monado`.
- `src/config.rs`, `src/settings.rs`, `src/status.rs`, `src/platform.rs`: the connection settings,
  the behaviour set from the web client (`agent-settings.json`), the status file, and what differs
  between Windows and Linux.
