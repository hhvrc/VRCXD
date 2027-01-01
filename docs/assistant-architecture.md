# How the VRCXD assistant works

VRCXD tracks VRChat with every AI service switched off. Start with the
[desktop guide](voice.md) for shortcuts or the [worker guide](../voice/README.md)
to host speech recognition. The [interactive map](assistant-architecture.html)
opens offline after you download it.

## Choose what to run

| Goal | Components to add to VRCXD |
| --- | --- |
| Use keyboard shortcuts or hear friend alerts | Desktop agent |
| Say a game command | Desktop agent and speech recognition worker |
| Ask about your game, friends or history | Paired coordinator, account-scoped MCP token and a worker with a language model |
| Ask for deeper research | Optional Hermes service with its own MCP token and model endpoint |

The same API serves [SQLite on one PC](local.md) and PostgreSQL on an always-on server.
The coordinator and inference worker are separate processes. They can share a machine.
Moving inference to another computer changes the worker address and trust configuration.
A gaming PC can handle wake detection and playback while another machine runs all models.

## A voice request

1. Enable listening on the PC and choose a microphone. The agent detects a wake word
   locally or waits for push-to-talk. Silence ends the clip. In paired mode it sends
   the triggered recording over HTTPS to `POST /v1/turn`. The VRCXD API never receives audio.
2. The coordinator asks the worker to transcribe. Recognized command openings such
   as “wear”, “toggle” and “shortcut” return the transcript to the PC immediately.
   The PC matches commands against the active account. Uncertain names can require
   clarification. A model response cannot authorize a game action.
3. For conversational turns, the worker classifies the utterance with brief context.
   The coordinator limits the model to valid dialogue choices for the current state.
   None of those choices can authorize game commands. A fictional scene and the turn
   that ends it skip account reads and shortcut handling.
   For ordinary questions, the coordinator uses the worker to select a read and
   phrase an answer. It reads VRCXD through `/1/mcp` using its own scoped credential.
   The permitted reads are `get_voice_context`, `get_social_context`,
   `get_my_avatars` and `get_avatar_controls`. They read stored facts without polling VRChat. The model sees
   selected facts and brief follow-up context, which can include names and locations.
   Only pair a worker you trust with this data.
4. The PC receives text and optionally synthesized audio. Conversation mode allows a
   short follow-up. The coordinator keeps recent context for up to a minute. It serves
   one paired account. Give each user a separate deployment and credentials.

Ordinary questions target five seconds to first audio. Model speed, network latency
and queueing all count. Commands still pay transcription and game or API latency.

## Who owns a shortcut?

With **Keep account shortcuts in VRCXD** enabled, the database owns the account's
avatar aliases, outfit presets, approved phrases and suggestion scores. The agent
reads them through `/1/accounts/{accountId}/voice-profile`. A save includes the
revision read by that editor. A conflicting save returns HTTP 409. Reopen the editor
to see the latest version. Saving unrelated settings preserves the profile.

On another PC, connect the agent, enable account profiles, add the same account with
empty commands, save and reopen. Microphone consent, calibration, credentials, wake
settings and permission to control the game stay on each PC. Keep a backup of the
database. In local mode, reinstalling the OS can erase that database too.

Explicit aliases select predefined actions. There is no scripting engine or automatic
promotion of a conversation into a command. The agent checks the current game and
avatar before applying OSC controls. Creating an instance opens its page in the running
game and leaves the decision to join or drop a portal to the player.

## Longer requests

With automatic research enabled, the fast worker can route a difficult question
to Hermes during the same planning call. Only the cleaned question and optional
recent exchange go to the research service. Simple lookups stay on the fast path.
“Ask Hermes …” explicitly starts a single background request. The desktop checks for a result while idle and speaks it once. Say
“cancel Hermes” to discard it. Discarding a result can leave work running until its timeout.
For one minute after delivery, “continue” can send the brief exchange back to Hermes.
The microphone still needs a wake word or push-to-talk after delayed speech. Normal commands
and questions do not wait for Hermes.

The research service starts the Hermes CLI with a temporary profile, a restricted
tool list and a separate read-only account token. Keep its network access limited to
the coordinator, MCP and a trusted model endpoint. It needs neither direct database
access nor a GPU device. A private model server can provide a larger context window
for research while a smaller model stays available for ordinary speech. Check the
context actually served and the memory available to simultaneous workloads.

## Spoken friend alerts

In Settings → Notifications, use **Spoken friend alerts** to select friends and
events. The server's notification router applies the speech schedule, Do Not Disturb,
quiet hours and cooldown before sending speech to the paired PC. No browser, model
or microphone is required. These rules supplement ordinary notification filters.
Voice registration, one-time watches and model-written event summaries remain proposals.

## Disable or recover

- Mute locally to stop listening. Manage spoken notifications separately.
- Remove the research endpoint from the coordinator and revoke the Hermes token to
  disconnect research. The ordinary question path has its own credential.
- Revoke the paired voice credential to remove access to account facts. Disable
  contextual replies to use plain transcription with a compatible worker.
- Before downgrading, back up account settings and the database. Older servers
  can discard unfamiliar profile fields when writing settings. Keep the old desktop
  configuration and binary together for rollback.

The [MCP proposal](assistant-mcp-plan.md) and [event proposal](proactive-voice-plan.md)
record earlier design discussions. Use this page and the setup guides for current behavior.
