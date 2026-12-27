# Shortcuts and voice

## Choose the parts you want

| Goal | What to set up | What leaves the gaming PC |
| --- | --- | --- |
| Use a safe avatar on joining a room without an 18+ gate | Pick one avatar in Settings → Social or in the avatar's Manage menu. Keep the agent and game log running. | The normal game log. No voice configuration is needed. |
| Run a shortcut from a keyboard or controller | Configure aliases and bind a button to a shortcut command. Leave `enabled` false. | VRCXD gets an account-bound command or a context read. Outfit controls use local OSC. |
| Speak fixed phrases | Set up the [speech worker](../voice/README.md) and enable voice on the PC. Leave `allowAi` false. | The worker receives a short microphone clip and candidate phrases after a trigger. Speech recognition still uses a model. |
| Use your own words | Also configure a language model on the worker and set `allowAi` true. | For unmatched phrases the worker can send text and choices to its configured model. |
| Listen for a wake word | Also set a local wake model path. | Detection runs on the CPU. No continuous audio stream goes to the worker. |

The worker can run on the same PC, on a LAN machine such as a GPU-equipped NAS, or on a hosted server.
The worker operator chooses where speech and language models run. Confirm that policy before sending
audio. A hosted speech provider can receive the recording even with `allowAi` false. Use a local
worker with local models to keep recordings and transcripts on your own machines.

## Start on a NAS with an RTX 3060

Use a Docker host with access to the NVIDIA card. The VRCXD server itself needs no GPU.
From `voice/`, copy [the GPU settings](../voice/env/gpu.env) to a private `.env` file.
Set a unique random `VOICE_TOKEN`, the name the PC connects to in `VOICE_SITE`, and the NAS's
LAN address in `VOICE_BIND`. Restrict access to your devices. For speech recognition alone,
remove the three language-model settings marked in the file before running the commands below.
If you keep those settings, add `qwen3-4b` after `large-v3` in the first command to download both models.

```sh
docker compose run --rm --build provision large-v3
docker compose up -d --build
docker compose ps
```

With the default internal TLS setting, verify and trust Caddy's public root certificate
(`caddy-data/caddy/pki/authorities/local/root.crt`) on the PC. Keep all private keys on the NAS.
Use `https://<VOICE_SITE>:8443` as the agent's worker URL. Test fixed phrases before enabling
free wording. To use the optional language model, restore the three settings, run
`docker compose run --rm --build provision qwen3-4b`, repeat `docker compose up -d --build`
and enable `allowAi` on the PC. Check free GPU memory when other services are busy.

## Configure the PC

Open **Voice settings…** from the agent tray. The Windows installer also adds **VRCXD Voice Settings**
to Start. On Windows, **Settings → Voice** in the web client can launch the editor through the
registered `vrcx://` handler. Use the tray if a different application owns that link.

1. Under **Connection**, enter the worker address and its dedicated token. **Test connection** sends
   one second of generated silence to the rehearsal endpoint. Leave free wording off for fixed commands.
2. Under **Commands**, enter your VRChat user ID. You can copy it from **Settings → Voice**. Add avatar
   names, outfit parameters and alternate phrases here. Keep the OSC type of each parameter.
3. Under **Microphone**, choose a device. Leave the wake model blank for push-to-talk. Enable voice
   under **Connection** to use **Calibration**. Recordings for calibration stay in memory on this PC.
4. Choose **Save & restart agent**. Join an instance and try **Push to talk** in the tray with “who joined”.
   Check the tray microphone switch if you previously muted it.

This works with either a local SQLite server or a remote server. The editor uses Edge app mode
on Windows where available and otherwise opens in the default browser. It listens on loopback
only while editing, for up to 20 minutes. Reopen it from the tray if it expires. The worker token
is stored in the local voice file. Keep that file private and out of shared backups.

For a worker with a private CA, an administrator can place `voice-trust.json` beside `voice.json`.
Set `origin` to the exact HTTPS origin (for example `https://voice.example.lan:8443`, without a
trailing slash) and `ca` to the base64 DER of the verified root certificate. For voice requests
to that origin the agent trusts only this CA. Normal certificate name and expiry checks still apply.
Other servers and the agent updater continue using system trust.

### Configure by hand

For keyboard shortcuts alone, complete steps 1 and 2 and leave voice disabled.
For speech, use the worker source from the same release tag as your agent.

1. Run `vrcxd-agent voice-setup` as the person playing VRChat. It writes a [disabled example](../agent/src/voice/example.json)
   once and prints the path. The file is `%LOCALAPPDATA%\VRCXD\voice.json` on Windows and
   `$XDG_STATE_HOME/vrcxd/voice.json` (normally `~/.local/state/vrcxd/voice.json`) on Linux.
2. Replace the example account key with your VRChat user ID and the avatar IDs with avatars you can wear.
   Each account gets its own list. Delete unused examples. Choose the exact names of controls exposed by
   your avatar. To use only avatar changes, remove the presets and any phrases pointing to them.
3. To speak, enter the worker's base URL without `/v1/command`, set its separate bearer token of at
   least 32 characters and set `enabled` true. Never use the VRCXD API token. Use HTTPS with a
   certificate trusted by the PC. Plain HTTP works only on numeric loopback such as `127.0.0.1`.
   Protect this file as a credential. The worker does not get your VRCXD token.
4. Run `vrcxd-agent voice-setup` again to check the file. Restart the agent after edits. Run one logged-in
   VRChat client with the game log enabled and enter an instance. Both the agent and server must support
   commands. The server rejects ambiguous games, even two clients of the same account on the PC.

For push-to-talk alone, leave `wakeModel` empty. Use the tray's **Push to talk** or the Windows
shortcut (the example uses Ctrl+Shift+F8). The button starts one utterance. Silence ends it, up to eight
seconds. Map a controller button to that key combination through your controller software if desired.
On Linux use the tray and install `parec` from PulseAudio utilities. A PipeWire PulseAudio server works too.

### Wake words and game commands

On Windows with the English (US) desktop speech recognizer installed, type one English word
such as **Claude** in **Microphone → Windows wake word** (`capture.wakeModel` becomes
`speech:Claude`). A hidden Windows PowerShell process runs System.Speech locally on the CPU.
Say “Hey Claude, can you hear me?” as one sentence, or say “Claude”, wait for the
chime and give one command. Windows passes only the words after “Hey Claude” to the worker
as audio. For separate commands the chime marks when to speak. Other wake models use the
two-step approach. Lower the threshold gradually if recognition misses your voice.
Calibration measures room noise and silence. Adjust the Windows recognition threshold manually.

**Launch and close VRChat by voice** (`gameControl`) keeps activation available while the agent
is connected and the game is closed. Say “launch the game” to start VRChat with the PC's launch
settings. In a room say “close VRChat”, then say “confirm close”. A different process
or room invalidates the request. On Windows the agent asks the game window to close normally.

**Recognize avatar and friend names automatically** (`discoverNames`) lets you say “switch my avatar
to Ember” or “join my friend Alex”. The agent searches uploads, favorites, local favorites and recent
avatars, or friends with a visible location. It rechecks the friend's location before sending a join
link to the running game. VRChat still decides whether you can enter. The agent reads out ambiguous
matches. Say “option two” or a more specific name. A model suggestion needs your
confirmation. If free wording is enabled, candidate names may be sent to the configured worker
and its model. These two switches default to off.

**Listening mode** defaults to Manual. Both opens the selected microphones, tracks each
noise floor and feeds the clearer signal into a single wake detector. Automatic prefers
the second device while SteamVR is running and the headset is not marked idle. Either mode
falls back to the available input and checks again for a disconnected one. Select each
input in Calibration separately. Silence duration and wake threshold are shared.

**Answer open-ended questions** is off by default. Turn it on with AI and spoken suggestions
to ask one question per trigger. The agent sends the transcript to the speech worker's
`/v1/answer` endpoint and reads back the text. It never treats that response as a command.
If listening outside the game is enabled, general questions also work while the game is
closed or the worker is waiting for a verified world. No account data is used for general conversation.
Voice actions in a running game still require a verified session.

**Let the worker answer about my VRChat account** requires one configured account and
[the paired assistant](../voice/README.md#paired-assistant). Leave it off for a shared worker.
One request to `/v1/turn` carries the triggered clip. The assistant can answer “Who's online?”,
“Which world am I in?” or “How much have I played this week?” using the account paired on
the server, even while the PC is waiting for game verification. It can send names and other
private information to the speech synthesizer and play them aloud. It keeps the last question
in memory for follow-ups for up to one minute of use. A command returns its transcript to
the PC for validation. No generated reply can authorize an action.

**Use Heart on the speech worker** is optional. Only enable it with a worker that
supports speech synthesis. Replies can include avatar, world and friend names.
The agent sends up to 360 characters of reply text with the voice token to
`POST /v1/speak` as `{"voice":"af_heart","text":"Yes, I can hear you."}`.
The response is raw mono 24 kHz signed 16-bit little-endian PCM, up to 35 seconds.
The standard transcription worker does not include this route. A separate CPU
service running Kokoro ONNX can serve it behind the same HTTPS proxy. If speech
fails the tray still shows the response. Loading and session errors stay silent.

**Suggest actions and listen for a reply** enables spoken feedback. With a wake word, you
have four seconds after a question to start one reply without another trigger. Otherwise
trigger again within 30 seconds. Other people and loudspeakers can answer too. Mute from
the tray whenever you want to stop listening.

Enable automatic names too for suggestions in a connected room. Try “I'm feeling comfy”,
“I'm bored”, “Where's everyone?” or “What did we do yesterday?”. Topics use local phrase
matching and, if allowed, the worker's choice among known topics. Ranking uses names,
recent activity and previous choices, without image analysis. The recap covers recent
log entries and the last wear time of each avatar. Choose an option number to apply a
suggestion. A world option creates an invite-only instance in Europe. The game still
enforces access. No option is applied just because a mood was recognized.

Say “Remember that I like this one for sleeping” with the avatar on. Preferences store
per-topic counts for avatar IDs and preset names locally by account. They contain no
recordings or transcripts. Say “forget voice preferences” and then “confirm forget” to
clear them. A reminder about a preset uses its current definition.

For a custom wake model, set `capture.wakeModel` to an absolute local path to a
[LiveKit WakeWord 2](https://github.com/livekit/livekit-wakeword) streaming ONNX keyword model.
The model determines the phrase. Pick a headset microphone by exact Windows endpoint name or ID,
or Linux PulseAudio source name. Empty means the system default. Avoid output monitors and loopback devices.
Test the wake threshold and silence interval in a quiet room first. A wake word can be triggered by
another speaker. VRChat's microphone is independent and may broadcast your command to others.

Use **Cancel voice command** to abandon a pending command. **Disable microphone** releases capture
and stays off across restarts until enabled again. Actions already sent to VRChat cannot be recalled.
Feedback appears in the tray and in enabled VR overlays. No speech service can enable the microphone remotely.

## Train recognition on the PC

Quit the running agent from the tray, then run `vrcxd-agent voice-train` in a terminal.
The wizard holds the agent lock so practice cannot run a live command. For a Windows release
binary use `Start-Process -Wait -NoNewWindow -FilePath .\vrcxd-agent.exe -ArgumentList voice-train`
in PowerShell to keep the shell from reading your answers. Leave VRChat muted or closed so other
players cannot hear your practice. Press Enter at the main menu to finish and start the agent again.

1. **Calibrate** in your usual environment. Record three seconds of room noise and three
   four-second command examples. If you use a wake word, record it separately three times. Ordinary commands also serve as examples that should never wake the microphone. The wizard
   measures background noise, pauses and wake sensitivity locally. It shows the proposed values
   before saving. The readings apply only to the configured microphone name and wake model path.
   Recalibrate if your system default microphone changes.
2. **Practice** by choosing the account and intended command. Approve sending one five-second
   clip to the configured speech worker. Its transcription service may be hosted. The language
   model is never asked. Check both the transcript and the destination before typing `yes`.
3. **Teach a typed phrase** if you already know the misrecognition. This requires no microphone,
   worker or enabled voice. Both forms of learning add a spoken alias for that account. They cannot
   teach save, confirmation, undo or cancellation. Existing commands take priority.
   The wizard accepts short phrases using basic Latin and Latin-1 letters, including æ, ø and å.
   For other scripts, configure `phrases` directly. Review inactive corrections after renaming avatars.
4. **Review or remove** individual corrections, clear calibration, or reset all training. Reset
   leaves `voice.json` and saved outfits alone.

For recording, voice must be enabled and the tray microphone switch must be on before quitting.
The wizard stores calibrated values and confirmed text corrections in `voice-training.json`
beside `voice.json`. It never saves audio. Learned phrases join the choices sent to the worker
on subsequent commands, so avoid private names. Calibration overrides manual values until cleared.

### Tuning tips

Start with push-to-talk and a distinctive alias for each avatar. If the recognizer consistently hears
“wear Amber” when you say “wear Ember”, add `"wear Amber": "wear Ember"` to that account's `phrases`
only if Amber is not a separate avatar. Test aliases with the language model off first. A mistaken
match can switch avatars, so prefer names that sound different over adding many near matches.

The agent estimates background noise while listening. If the wake word fires on game audio, use a
headset microphone and raise `capture.threshold` in small steps. Lower it if the agent misses the
wake word. Increase `capture.silenceMs` if it cuts you off during pauses. Restart after edits.
These settings do not identify the speaker or train a personal model.

## Commands

With the example names, say “wear Ember”, “load night mode”, “save as night mode”, “confirm save”,
“undo that”, “who joined”, “do not disturb”, “turn off do not disturb” or “cancel”.
Do Not Disturb controls VRCXD notifications. Use `phrases` to map another wording or language to an
existing phrase. A shortcut can also be launched without a microphone.

```sh
vrcxd-agent shortcut "wear Ember"
vrcxd-agent shortcut "load night mode"
vrcxd-agent shortcut "save as night mode" --confirm
```

Enable OSC in VRChat for outfits. An outfit specifies one avatar and a map of its parameter names to
typed values. Use JSON booleans, whole numbers from 0 to 255, or decimal numbers from −1.0 to 1.0.
The agent discovers VRChat's own loopback OSCQuery endpoint. Loading a preset requests its avatar if
necessary, waits for its controls and checks values after sending them. A timeout can leave a partially
applied outfit. A preset cannot change an avatar's own implementation or make unavailable controls writable.

Saving captures only the controls named in the preset. A spoken save needs “confirm save” within 30 seconds.
Saved values live beside the configuration in `outfits-<user ID>.json`. If the configured parameter set
changes, capture again. Undo remembers one change in the current voice session. A combined avatar and
outfit change remembers the previous avatar. A same-avatar change remembers the prior parameter values.
The shortcut CLI has no persistent undo history.

## Trust and limits

The worker returns an index into the offered phrases or no match. The PC resolves the actual action.
VRChat credentials, account IDs, avatar IDs and OSC addresses are not sent as command arguments to the model.
Do not put private data in the spoken names themselves. Treat a worker as able to choose any offered phrase.
The agent checks the live account, game and room again before acting. The server also checks the session and
rejects repeated command IDs. A configured safe avatar restricts voice avatar choices in ungated instances.
Choosing a safe avatar cannot certify that an avatar or one of its outfits is appropriate. The owner selects it.

The optional [paired assistant](../voice/README.md) uses three account-scoped MCP reads on the API host.
Hermes can use its own credential independently. The inference worker needs neither credential nor database access. For custom hosting implement the [worker contract](../voice/vrcxd_voice/protocol.py) and keep model credentials
on the worker. To avoid all model use, leave voice disabled and use direct shortcuts.

### Asking about the current game

In contextual mode the assistant interprets “here” as your current VRChat instance.
“How long have I been here?” uses the current lobby join time. “How long have I been
online?” uses the current game start reported by the connected desktop agent. This
measures the game session across world changes, not website login time. Without a
reliable timestamp it says it cannot verify the start. Ask “And overall?” or “What
about this lobby?” to switch between them.

Ask “What's Pax up to?” to check a friend's visible presence. Decorative symbols
and trailing digits can be omitted. When several friends fit, choose a name or
say “the second one”. A private location stays private. The language model gets the
previous topic for follow-ups, without the retrieved friend list or account secret.
