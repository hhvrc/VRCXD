# VRCXD voice and Hermes integration plan

[Interactive architecture map](assistant-architecture.html) · [Proactive event proposal](proactive-voice-plan.md)

Implementation in progress, December 2026. The first release targets three read-only tools
and separate credentials for voice and Hermes. Connect Hermes to the URL copied from
Settings → Integrations using Streamable HTTP and its own bearer token over HTTPS or
a private tunnel. Keep the secret in the client’s credential store. Voice setup is in the
[worker guide](../voice/README.md). The latency goal below still needs a live check.

The user runs Hermes locally. VRCXD must remain usable with
voice disabled, with no model loaded and without Hermes. Keep the current tray integration.

## What success sounds like

> Who's here that I've played with before?
>
> I recognize two people from previous sessions, Alex and Sam.
>
> When did I last see the second one?
>
> You last saw Sam on Saturday in the café.
>
> Can I join Alex later?
>
> I can check where Alex is now. I can't predict whether they'll be joinable later.

These are synthetic examples. The second answer must resolve the second person in the
spoken list, exclude the current visit and qualify incomplete coverage. An informational
question about joining must never join someone.

## Deployment and ownership

- The desktop agent detects the wake word, picks a microphone, plays replies, binds the
  running game and validates commands. It sends one triggered clip for a contextual turn.
- The optional paired assistant beside VRCXD handles conversation, reads selected tools and
  formats short spoken answers. It remains a separate service so its failure cannot stop tracking.
- The inference host provides Whisper, Qwen and Heart over authenticated HTTPS. It needs no
  VRCXD token or direct database access. Keep the existing GPU models and CPU speech synthesis.
  T3 stays disconnected. No new container, model download or GPU allocation is required.
- Hermes and the assistant are independent clients of the same Streamable HTTP endpoint,
  `/1/mcp`. Hermes can investigate broader questions using its own model. A headset question
  does not wait for a local Hermes process. Use the [Hermes HTTP MCP client](https://hermesagent.com/docs/user-guide/features/mcp)
  with a separate bearer credential over verified HTTPS or a protected tunnel.
- Keep the worker provider configurable. Local-only SQLite, self-hosted PostgreSQL and
  installations without a GPU use the same query contracts. Sending account results to an
  external model requires an explicit choice. Names and profile text are untrusted data.

## Baseline and gaps

The running endpoint advertised 36 tools. Three can replace shared memos. Read-only probes
of `get_current_instance`, `get_online_friends` and `get_my_activity` succeeded with the
existing full credential. The paired assistant calls six history tools and six account REST
routes. Its present credential grants broad API access. Do not copy that credential into Hermes.

The current voice router chooses one intent and a name. It retains the previous question
for a follow-up, but has no ordered list of the people it spoke about. It cannot reliably
answer multi-part questions. The current world lookup can fall back to partial presence
data. The PC still requires a verified game for actions.

## Delivery order

### 1. Establish the access boundary and deliver one complete question

Give the voice assistant and Hermes independently revocable credentials, each bound to one
account. Build on the existing MCP endpoint. Keep the normal API token for administration.
Use a separate MCP-only authentication scheme with header-only credentials, a random secret
shown once, its digest in storage, expiry and immediate revocation. Provide create, list,
rotate and revoke controls in Settings. Cover PostgreSQL migrations and existing SQLite file
upgrades. Check access on every request, including after reconnect.

Start with “Which friends are online?” End to end, both clients should obtain the same count,
names and public world labels from the same account. Only offer tools that have passed a
visibility review. Enforce the allow-list in both discovery and execution. Reject account
overrides without listing other accounts. Exclude raw location tags, invite secrets, notes,
memos, private nicknames, session metadata and moderation fields. Do not grant integration
credentials access to REST, cookies, the websocket, Hangfire or memo writes.

**Release gate.** Use two accounts with overlapping friends, disjoint histories and the same
world. Test wrong-account requests, guessed tool names, disambiguation, pagination, expiry,
revocation, and URLs containing a token. Check nested fields and errors as well as top-level
objects. Verify the old first-party client still works. Give Hermes a configuration example
with a placeholder only after the server passes these checks.

### 2. Make lobby, friends and avatars useful from either client

| User question | Server work | Answer rule |
| --- | --- | --- |
| Who's here? Who just joined? | Extend `get_current_instance` using `GameLogQueries.PlayerListAsync` and `get_game_log` | Include observation source, time, self flag and count. Distinguish partial presence from a PC-observed room. |
| Who have I met here before? | Add a bounded prior-encounter projection for the current roster in the game log feature | Exclude this stay and the speaker. Only use visits visible to this account. No query per player. |
| Where are my friends? Who can I join? | Reuse `get_online_friends` and stored world labels. Move eligibility rules to shared friend queries. | Group by world. Distinguish private, traveling, uncertain and likely joinable. Never promise a free slot. |
| What am I wearing? What can I switch to? | Add stored-only `get_my_avatars` over current avatar ID, own uploads, local and VRChat favorites, and usage history | Deduplicate, filter hidden or missing entries, label sources. Local presets remain on the PC. |
| When did I last see Sam? What did we play last week? | Reuse encounter, copresence, game sessions, activity and summary tools after checking visibility | Resolve names within the account, ask on ambiguity, pass the user's time window and local offset. |

The broad tools are unsuitable for scoped users until their underlying queries enforce
visibility. In particular, avoid global user search and shared memo results. Keep feature
logic in `server/Common/Features`. MCP and REST call the same feature queries. Never call
VRChat from MCP, including indirect stale-cache refreshes. Page using totals and cursors.
Use the existing request-budget and query-count tests with small and large fixtures.

### 3. Move the paired assistant to the scoped interface

Replace the six REST reads in `voice/vrcxd_voice/live.py` incrementally. Compare outputs
against fixtures, including empty, stale, private and over-200-player results. Use a
standards-compatible MCP client with session initialization, JSON and event-stream handling,
structured content, cancellation and errors. Do not assume a single event data line.
Once coverage matches, remove the general API token from the assistant service. Keep the
PC pairing token distinct from the inference and MCP credentials. Restrict the assistant
route to paired devices. Document service configuration and recovery in the deployment repo.

**Release gate.** The assistant answers with only its scoped credential. Revoking Hermes
does not interrupt voice. Revoking voice stops lookups without interrupting tracking or
general conversation. A failed lookup produces an explicit unavailable answer, never a
guessed fact or a command.

### 4. Support natural follow-ups without giving the model control

- Normalize greetings and fillers. Transcribe once. Preserve exact local aliases before a
  general answer can swallow them. Return the original recognized phrase separately from
  any generated text, and reuse that transcript for matching. Never treat an answer as input
  to the action parser. Keep pending confirmations on their existing dedicated path.
- Use fixed handlers for frequent questions. For other wording, Qwen proposes up to three
  typed read steps with a subject, period and filters. Validate them against a small schema.
  Run independent reads concurrently within one budget. Resolve identities in trusted code.
  No model-supplied SQL, URLs, account IDs, executable strings or arbitrary tool names.
- Keep the last intent, spoken candidate order, stable entity references, time window and
  pending clarification in memory per pairing and account for 60 seconds. Discard them on
  account change, disconnect or cancellation. Invalidate room-specific references on a move.
  Allow one clarification retry. A fresh request or “never mind” ends a pending clarification.
- Answer from returned facts. Keep the first sentence short and offer more on request.
  Distinguish unknown, stale, partial and empty results. Treat a malicious display name,
  status or world description as text. Never read sensitive fields aloud.

### 5. Protect actions and latency throughout the rollout

Run explicit, unique commands through the PC's existing validation and `VoiceCommands`.
Reject negation and unhandled compound instructions. Require confirmation for fuzzy,
model-selected or ambiguous matches, closing the game and overwriting presets. Recheck
account, game, room, current avatar and safe-avatar policy immediately before execution.
Keep one-use command IDs. Never replay an action after timeout. Keep Hermes read-only.
A future MCP action proposal would require explicit permissions and PC confirmation.

Target a 95th percentile under five seconds from end of speech to first audible response
for ordinary lookups. Reserve 0.8 s for endpoint detection, 0.8 s for transcription,
0.6 s for routing, 0.6 s for reads, 1.5 s for first speech and 0.7 s for transport and
playback. These are design budgets. Existing synthetic HTTP timings exclude microphone
and playback. For avatar changes record dispatch and confirmed result separately from
VRChat loading the model.

Pass a single deadline through the turn, reuse connections, synthesize the first sentence
early and prevent duplicate synthesis after a timeout. Log stage timings and outcomes only.
Test model, TTS and MCP outages independently. Use routine timing data and synthetic fixtures.
No GPU stress test or change to Immich is needed for this plan.

## Verification and rollback

Extend `McpTests`, `QueryCountTests`, `VrchatRequestBudgetTests`, the Python voice tests,
Rust agent tests and the tray settings browser test. Add a shared set of synthetic English
and Norwegian turns with the expected tool, account, redactions, spoken facts and allowed
actions. Include “Hey, who's online?”, “the second one”, “don't switch”, an unknown name,
a room change during speech and a malicious name. Run the same read scenarios through a
standard MCP client and the paired assistant. Test game mutations against fakes.

Roll out additively. Keep the old voice mode available, introduce scoped reads before
removing the assistant's broad credential, then enable contextual reads per pairing.
If the new path fails, disable contextual reads and retain ordinary commands and tracking.
Do not restore an admin credential as an automatic fallback.
