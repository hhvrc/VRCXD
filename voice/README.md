# Voice worker

Recognizes voice commands and optionally answers spoken questions for the
[agent](../agent/README.md) on the PC that runs VRChat. There are three programs here. Only the first
is needed for voice commands:

| Program | Does | Listens on | Holds |
| --- | --- | --- | --- |
| Worker, `vrcxd_voice` | Speech to text, picking a command, wording an answer | 8090, behind Caddy on 8443 | the voice token, no VRCXD credential |
| [Coordinator](#paired-assistant), `vrcxd_voice.assistant` (optional) | Answers questions about one VRChat account from VRCXD's stored data | 8444, TLS | the voice token and a read-only MCP token |
| [Research service](#hermes-research), `vrcxd_voice.research` (optional) | Handles explicit research and optional automatic reasoning | 8447, TLS | its own token and its own read-only MCP token |

None of them can act in the game. A command comes back as an id the PC offered, or as a transcript the PC
checks itself, and an answer is only text and sound. What the commands do and how to set up the PC is in
[docs/voice.md](../docs/voice.md).

The worker handles a command in these steps:

1. **Speech detection** (Silero, on the CPU). Silence and noise end here.
2. **Speech to text**: Whisper on a GPU or CPU, or a transcription service you configure.
3. **Matching**: a phrase said word for word, apart from case, punctuation, spacing and words such as
   "please", is the command. Nothing is guessed.
4. **Language model**, optional. It is asked only when the request has `"allowAi": true` and the matcher
   found nothing. It can answer only with an offered id or "none", and is asked twice, with the list in
   opposite orders; an answer that changes is dropped.

## Where it runs

| Setup | Settings | Leaves your network |
| --- | --- | --- |
| NAS or other PC with an NVIDIA card | [env/gpu.env](env/gpu.env) | nothing |
| Any machine, the gaming PC included, on the CPU | [env/cpu.env](env/cpu.env) | nothing |
| Hosted transcription | [env/hosted.env](env/hosted.env) | every recording with speech in it |
| Hosted language model | [env/hosted.env](env/hosted.env) | what you said and the command list, with `allowAi`; with the coordinator also the facts it looked up, such as friends' names and worlds |
| No language model | leave `VOICE_LLM_URL` empty | nothing |

Turning speech into text always needs a model. Without any, use shortcuts instead of voice.

Hosted services are off until you give a URL and set `VOICE_STT_HOSTED_CONSENT` or
`VOICE_LLM_HOSTED_CONSENT` to `true`; each covers only its own service. Any address other than an IP
address in a private range, `localhost` or a name without a dot counts as hosted and must be `https`.
Without `docker-compose.hosted.yml` the worker's container has no way to the internet at all.

## Set up

Docker with Compose is needed. For the GPU also NVIDIA's driver and the
[NVIDIA Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html);
this must print your card:

```sh
docker run --rm --gpus all ubuntu:24.04 nvidia-smi
```

Then, in this directory:

```sh
cp env/gpu.env .env                                # or cpu.env, hosted.env
openssl rand -hex 32                               # VOICE_TOKEN in .env
$EDITOR .env                                       # VOICE_SITE and VOICE_BIND too
docker compose run --rm provision large-v3 qwen3-4b
docker compose up -d --build
docker compose ps                                  # worker: healthy
```

`VOICE_TOKEN` is a token of its own. Do not reuse the VRCXD server's, which can act as your VRChat account.
All tokens and who holds them are under [Tokens](#tokens).

`provision` downloads the named models from Hugging Face into `./models`, at a pinned revision, and
checks the weights' SHA-256. It is the only step that needs the internet, and nothing sends what you
say. Hosted transcription needs no Whisper model.

| Model | Download | Use |
| --- | --- | --- |
| `large-v3` | 3.1 GB | The most accurate, notably for Norwegian. For a GPU |
| `large-v3-turbo` | 1.6 GB | Faster and smaller, somewhat less accurate. `VOICE_WHISPER=large-v3-turbo` |
| `small` | 0.5 GB | For the CPU |
| `qwen3-4b` | 2.5 GB | The language model |

For another Whisper model, put its CTranslate2 files in `models/<name>` and set `VOICE_WHISPER=<name>`.
For another language model, put its GGUF file under `models/` and set `VOICE_LLM_FILE` to its path there.

### Memory on a 12 GB RTX 3060

`large-v3` as `int8_float16` and `qwen3-4b` with its 16384 token context are estimated to need 8 to 9 GB
together. This has not been measured on that card: look at `nvidia-smi` after a few commands. If the
card is short of memory, use `large-v3-turbo`, lower `VOICE_LLM_CONTEXT`, or leave the language model
out. The context has to hold the command list: 256 long phrases need all of it, a few dozen short ones
fit in 4096. A list that does not fit makes `allowAi` commands fail with 503.

### On the CPU

`small` needs a few seconds per command on a desktop processor. The language model works too, but takes
tens of seconds for its first answer; raise `VOICE_TIMEOUT_SECONDS` to 100 or so.

### Without Docker

On the gaming PC itself, with Python 3.13 or newer:

```powershell
py -m venv .venv
.venv\Scripts\python -m pip install --require-hashes -r requirements.txt
.venv\Scripts\python -m vrcxd_voice.provision small
$env:VOICE_TOKEN = "..."; $env:VOICE_WHISPER_DIR = "models\small"
.venv\Scripts\python -m vrcxd_voice
```

It listens on `http://127.0.0.1:8090`. The agent accepts plain HTTP on that address only; do not change
`VOICE_HOST` without putting TLS in front.

## TLS

The token and your voice cross the network, so Caddy ends TLS in front of the worker, on
`https://<VOICE_SITE>:<VOICE_HTTPS_PORT>`. The worker's own port is not published.

- **`VOICE_TLS=internal`** (default): Caddy's own certificate authority, for a LAN name or address. The PC
  has to trust it once. If the host directory is restricted, use
  `docker compose cp caddy:/data/caddy/pki/authorities/local/root.crt ./root.crt`
  to export only the public certificate. Copy `caddy-data/caddy/pki/authorities/local/root.crt` from the worker's machine
  over a channel you trust, then on Windows, as the user the agent runs as:
  `certutil -user -addstore Root root.crt`. On Linux add it to the system's store
  (`update-ca-certificates` or `trust anchor`). Whoever has `caddy-data` can pose as any site to that
  PC, so keep it private.
- **Your own certificate**: put it in `certs/` and set `VOICE_TLS=/certs/fullchain.pem /certs/key.pem`.
  Run `docker compose restart caddy` after renewing it.

`VOICE_SITE` must be exactly the name or address in the agent's URL. `VOICE_BIND` is the address it
listens on; keep it to the LAN or a VPN and do not forward the port from the internet.

## API

`POST /v1/command` with `Authorization: Bearer <VOICE_TOKEN>`:

```json
{
  "audio": "<base64: raw mono 16 kHz signed 16 bit little endian, at most 8 seconds>",
  "choices": [{ "id": 0, "phrase": "open friend list" }],
  "language": "auto",
  "allowAi": false
}
```

There are at most 256 choices, with distinct ids from 0 to 255 and phrases of 1 to 160 characters.
`language` is `auto`, which picks from `VOICE_LANGUAGES`, or a Whisper code such as `en` or `no` (`nb` and
`nb-NO` work too). `allowAi` may be left out and is then false. The answer is `{"id": 0}`, or
`{"id": null}` when nothing was said, nothing fits, or
more than one choice does.

`POST /v1/rehearse` takes exactly `audio` and `language` and answers `{"transcript": "..."}` or
`{"transcript": null}`. The agent's setup uses it to show how a phrase is heard, and the coordinator to
transcribe. It never asks the language model.

`POST /v1/answer` takes exactly `{"allowAi": true, "text": "Why is the sky blue?"}`, with 1 to 1024
characters of text, and answers `{"text": "..."}`, at most 360 characters. The coordinator adds `facts`, a
list of at most two entries and 6000 characters of JSON, which the model is told to rely on for anything
personal or current.

`POST /v1/route` takes the same body without `facts` and answers with what to look up:
`{"reads": [{"source": "online", "name": "", "window": "default"}]}`, at most two reads from the fixed lists
in [context.py](vrcxd_voice/context.py). Only the coordinator uses it. The worker looks nothing up itself.

The last two need a language model and answer 503 without one. The worker keeps no conversation history.

There is no `/v1/speak` or `/v1/turn` here. `/v1/turn` is the coordinator's. `/v1/speak` belongs to a
separate speech synthesizer, described in [docs/voice.md](../docs/voice.md).

Anything but a 200 is a failure and not "not understood". The body is `{"error": "..."}`:

| Status | Meaning |
| --- | --- |
| 400, 413 | The request breaks the rules above |
| 401 | No token, a wrong one, or the coordinator's token on `/v1/command` |
| 404 | No such endpoint |
| 408 | The body took longer than 10 seconds to arrive |
| 429 | `VOICE_CONCURRENCY` and `VOICE_QUEUE` are used up; `Retry-After` says when to try again |
| 500 | An unexpected error; the log has its type only |
| 503 | A service is unreachable, missing or gave an unusable answer, or `VOICE_TIMEOUT_SECONDS` passed |
| 502 | From Caddy: the worker is not running or still loads its model |

`GET /ready` needs no token and answers `{"ready": true}` once speech can be recognised. It does not
cover the language model: `docker compose ps` shows that one's health.

## Privacy

In the worker, recordings and transcripts exist in memory only while a request is handled. They are never written or
logged; the log has a request's status, the step that answered and the time it took. The containers are
read-only, and the language model runs without its web page, slot view and prompt logs. It keeps the
last prompt, with what was said, in its own memory until the next one or a restart. ONNX Runtime's and
the Hugging Face client's telemetry are switched off. What a hosted service keeps is up to that service.
What the coordinator and Hermes see and keep is [below](#what-is-shared-and-kept).

## Settings

| Variable | Default | |
| --- | --- | --- |
| `VOICE_TOKEN` | required | At least 32 printable ASCII characters, no spaces |
| `VOICE_COORDINATOR_TOKEN` | none | A second token, different from `VOICE_TOKEN`, that works on `/v1/rehearse`, `/v1/route` and `/v1/answer` only. See [Tokens](#tokens). |
| `VOICE_DEVICE` | `cpu` | `cuda` in `docker-compose.gpu.yml` |
| `VOICE_COMPUTE_TYPE` | `int8`, on CUDA `int8_float16` | CTranslate2's compute type |
| `VOICE_CPU_THREADS` | `0` | 0 lets CTranslate2 choose |
| `VOICE_WHISPER` | `small` | The directory under `models/`; without Docker `VOICE_WHISPER_DIR`, its path |
| `VOICE_LANGUAGES` | `en,no` | What `auto` chooses between |
| `VOICE_CONCURRENCY`, `VOICE_QUEUE` | `1`, `2` | Requests handled at once, and waiting |
| `VOICE_TIMEOUT_SECONDS` | `15` | For one request, waiting included |
| `VOICE_STT_URL`, `_MODEL`, `_API_KEY`, `_HOSTED_CONSENT` | none | A transcription service, up to `/v1`, instead of Whisper here |
| `VOICE_LLM_URL`, `_MODEL`, `_API_KEY`, `_HOSTED_CONSENT` | none | The language model, up to `/v1` |
| `VOICE_GPU` | `0` | Which card, as `nvidia-smi` numbers them |
| `VOICE_HOST`, `VOICE_PORT` | `127.0.0.1`, `8090` | Without Docker only |

A transcription service has to offer OpenAI's `/audio/transcriptions`. With `language` set to `auto` it
decides on the language by itself; `VOICE_LANGUAGES` then counts only when it names a single one. A language
model service has to offer `/chat/completions` with `json_schema` response formats, `temperature` 0 and
`max_completion_tokens`. Reasoning models that refuse a temperature do not work.

## Paired assistant

The coordinator answers “Who's online?” or “How long have I been here?” from what VRCXD has stored. It
serves one VRChat account and one PC. It needs Python 3.13 or newer and nothing from `requirements.txt`.

It has to run on the machine that serves the VRCXD API, because it reaches the API on `127.0.0.1` only. The
worker can be there too or on another machine, such as the one with the GPU. A question goes:

1. The PC sends the clip to `/v1/turn`. The worker transcribes it (`/v1/rehearse`).
2. A command is returned to the PC as a transcript, without asking a language model. That includes
   “jacket off”, “take off my jacket”, “set hair to three”, “glow to fifty percent” and “switch back”.
   A bare name (“jacket”, “hair 3”, “hide the wings”) is one only if the worn avatar has that control.
   The coordinator knows this from the shared avatar snapshot, else from the PC's live controls over
   MCP. It compares those names itself and sends none of the MCP ones to the model. Without the
   trigger, in a hands-free follow-up, a bare name stays conversation.
3. For a question, the worker's language model picks at most two lookups (`/v1/route`). The coordinator
   checks them against its fixed list and refuses a name that is not in your question or the exchange before it.
4. The coordinator reads them over MCP and strips ids, links and every field it does not know.
5. The worker words the answer from those facts (`/v1/answer`).

### Set up

1. Get the worker running with a language model, and test voice commands from the PC first.
2. Start the VRCXD server with `VRCX__MCP__ENABLED=true`. In **Settings → Integrations**, under **Assistant
   access (MCP)**, choose **Add for paired voice** and copy the secret. It is shown once.
3. Get a TLS certificate for the coordinator. A self-signed one will do, with the address the proxy uses:

   ```sh
   openssl req -x509 -newkey rsa:3072 -nodes -days 365 -subj "/CN=coordinator" \
     -addext "subjectAltName=IP:192.0.2.10" -keyout coordinator.key -out coordinator.pem
   ```

4. Write the settings to a file outside this checkout that only the service's user can read:

   ```sh
   VOICE_TOKEN=<the worker's VOICE_TOKEN>
   ASSISTANT_WORKER_TOKEN=<the worker's VOICE_COORDINATOR_TOKEN, if you set one>
   ASSISTANT_MCP_TOKEN=vrcxd_mcp_...
   ASSISTANT_SHARE_CONTEXT=1
   ASSISTANT_WORKER=https://voice.example.lan:8443
   ASSISTANT_CA=/etc/vrcxd-voice/root.crt
   ASSISTANT_BIND=192.0.2.10
   ASSISTANT_CERT=/etc/vrcxd-voice/coordinator.pem
   ASSISTANT_KEY=/etc/vrcxd-voice/coordinator.key
   ```

   Leave the `ASSISTANT_WORKER_TOKEN` line out if there is no such token.
5. Start it from this directory, or have a service manager do so with the same file:

   ```sh
   set -a; . /etc/vrcxd-voice/assistant.env; set +a
   python3 -m vrcxd_voice.assistant
   ```

6. The agent has one worker URL, so the proxy there has to send `/v1/turn` to the coordinator and the rest
   to the worker. The [Caddyfile](Caddyfile) here does not. Put `coordinator.pem` (never the key) in `certs/`,
   add this above the last `handle` block and run `docker compose restart caddy`:

   ```caddyfile
   handle /v1/turn {
     request_body {
       max_size 350KB
     }
     reverse_proxy https://192.0.2.10:8444 {
       transport http {
         tls_trust_pool file /certs/coordinator.pem
       }
     }
   }
   ```

   Let only that proxy reach port 8444. Another proxy has to keep `Authorization` and `Content-Length`; the
   coordinator does not take chunked bodies.
7. [Turn it on at the PC](#turning-it-on).

| Variable | Default | |
| --- | --- | --- |
| `VOICE_TOKEN` | required | The token the PC sends. The same as the worker's, as the agent uses one for both |
| `ASSISTANT_MCP_TOKEN` | required | The secret from **Settings → Integrations**. Starts with `vrcxd_mcp_` |
| `ASSISTANT_SHARE_CONTEXT` | required | `1`: you agree that the worker and its language model get the looked up facts |
| `ASSISTANT_WORKER` | required | The worker's origin without a path. `https`, or `http` on `127.0.0.1` or `[::1]`, such as `http://127.0.0.1:8090` |
| `ASSISTANT_WORKER_TOKEN` | `VOICE_TOKEN` | What it sends the worker, except for `/v1/speak` |
| `ASSISTANT_CA` | the system's | The CA that signed the worker's certificate, for `VOICE_TLS=internal` Caddy's `root.crt` |
| `ASSISTANT_MCP_PORT` | `5280` | The VRCXD API's port on `127.0.0.1` |
| `ASSISTANT_BIND` | required | The address to listen on. The port is always 8444 |
| `ASSISTANT_CERT`, `ASSISTANT_KEY` | required | Paths of its certificate chain and key |
| `ASSISTANT_RESEARCH` | none | The [research service](#hermes-research)'s origin. Needs the next two |
| `RESEARCH_TOKEN`, `RESEARCH_CA` | none | That service's token, and the CA or certificate to trust it by |

### Turning it on

Nothing of this happens by default. The operator sets `ASSISTANT_SHARE_CONTEXT=1`, and in the agent's
**Voice settings…** all of these have to be on, with exactly one account under **Commands**:

- **Allow a language model for unmatched phrases** (`allowAi`)
- **Suggest actions and listen for a reply** (`assistant`)
- **Answer open-ended questions** (`conversation`)
- **Let the worker answer about my VRChat account** (`contextual`)

Without the last one the agent uses `/v1/command`, `/v1/rehearse` and `/v1/answer` as before, and no account
data is involved. **Use Heart on the speech worker** (`heartVoice`) also asks for speech. Leave it off
unless the worker's origin has a `/v1/speak`: without one, replies are only shown in the tray.

### Tokens

| Token | Held by | Opens | Does not open |
| --- | --- | --- | --- |
| `VOICE_TOKEN` | PC, worker, coordinator | Everything on the worker, and `/v1/turn` | VRCXD |
| `VOICE_COORDINATOR_TOKEN`, on the coordinator `ASSISTANT_WORKER_TOKEN` | worker, coordinator | `/v1/rehearse`, `/v1/route`, `/v1/answer` | `/v1/command`, `/v1/turn`, VRCXD |
| `ASSISTANT_MCP_TOKEN` | coordinator | `get_voice_context`, `get_my_avatars`, `get_social_context` and `get_avatar_controls` for one account | Other tools and accounts, any write, the rest of the API |
| `RESEARCH_TOKEN` | coordinator, research service | `/v1/research` | Everything else |
| Hermes's MCP token | research service | The same four tools for its account | As above |

- Make each its own. The programs refuse some mix-ups, not all of them. Never use the VRCXD API token for any.
- Whoever has `VOICE_TOKEN` can ask about the paired account through `/v1/turn`. Do not share the token or
  the deployment between people.
- The PC never gets an MCP token, and no language model is shown any token.
- An MCP token expires (90 days unless you chose otherwise) and can be rotated or revoked in **Settings →
  Integrations**, at once. Restart the coordinator with the new secret after rotating.

For Docker, set `VOICE_COORDINATOR_TOKEN` in the worker's private `.env` and recreate
the worker. Set the same value as `ASSISTANT_WORKER_TOKEN` on the coordinator.
Leave both unset for the single-token setup.

### `POST /v1/turn`

Upgrade the worker before the coordinator. The coordinator uses the authenticated
`/v1/route` endpoint with a `VRCXD-Dialogue` header for a constrained model decision
before planning lookups. A worker or proxy that ignores this header returns a lookup
plan instead. The coordinator rejects it to avoid treating fictional dialogue as live data.

With `Authorization: Bearer <VOICE_TOKEN>` and a body of at most 350000 bytes:

```json
{ "audio": "<as for /v1/command>", "language": "auto", "allowAi": true, "speak": false, "includeHeard": true }
```

`allowAi` must be `true` and `speak` is required. Optional fields include `includeHeard`,
`continuation` (a hands-free question whose transcript can never run an action on the PC)
and `liveAvatar` (name up to 96 characters, `switchEnabled` boolean and `toggleLabels`
with up to 48 strings of 32 characters each). The coordinator strips these fields before
transcription. The snapshot can reach the answer model and supersedes cached avatar
selection for this turn. Other fields, including the account, are rejected. Possible responses include

- `{"transcript": "wear Ember"}` for the PC to handle as a command, or `null` when nothing was understood;
- `{"text": "...", "pcm": null, "heard": "..."}`, an answer. `pcm` is base64 of raw mono 24 kHz signed 16 bit
  little endian audio when `speak` was true and there is a synthesizer. `heard` is there with
  `includeHeard`, so that a phrase configured on the PC wins over an answer.

### What is shared and kept

- The worker and its language model get the transcript and the facts looked up for it: names, worlds,
  avatars, times. With a hosted language model they leave your network.
- For 60 seconds after an answer the coordinator keeps the question and the answer, shortened and in memory,
  and uses them for likely follow-ups. So an answer's names can reach the model again.
- The model decides whether the current turn starts a scene, continues the conversation or
  changes topic. This classification can see the shortened previous exchange even when the
  answer itself starts fresh. Fiction keeps a short setup and the latest dialogue for up to
  a minute between turns. It bypasses account lookups, research and commands, including during exit.
- “Ask Hermes” sends the question to Hermes and its model provider. With automatic routing enabled,
  complex questions and the previous brief exchange can reach that provider too. Within a
  minute of the answer, a request for more detail can resume the research.
- The coordinator logs times and types of errors, never what was said or answered.

### When something fails

| What happens | Why |
| --- | --- |
| It exits at start | A setting is missing or refused. The error names the missing variable or the rule |
| “I couldn't verify that in VRCXD.” | A lookup or the language model failed, or time ran out. It does not guess instead. Check that MCP is on, the MCP token is valid and the worker has a language model |
| “I can't register alerts yet. No alert was set.” | You asked to be told about something later, which it cannot do |
| 503 | The worker did not transcribe: unreachable, refused the token or its certificate, busy or too slow |
| 400, 401, 413 | A wrong body, a wrong token, or a body that is too large or has no `Content-Length` |
| 404 at the PC | The proxy does not route `/v1/turn`. The agent then goes on without the coordinator |
| An answer without sound | No synthesizer, or it failed. `pcm` is `null` and the agent asks `/v1/speak` itself |

A turn has 4.2 seconds for transcribing, looking up, answering and speaking, which cannot be changed. A
worker on the CPU rarely makes that. Turns are handled one at a time. There is no health endpoint; a `POST`
to `/v1/turn` without a token that gets 401 shows that it runs.

## Hermes research

Optional, for questions that need several lookups. Say “ask Hermes who I spent most time with last month”,
and the PC speaks the result when ready. For a minute after delivery, “continue”, “go on”,
“keep going”, “tell me more” or another “ask Hermes” can include the last research exchange.
On the paired coordinator, set `ASSISTANT_AUTO_RESEARCH=1` only if the user agrees to share
complex questions and short follow-up context with this research provider. The default is off.
When the desktop supports automatic delivery and Hermes is available, the fast worker can
select deeper reasoning in its usual routing request. It never provides Hermes with tool
arguments. While busy, ordinary questions stay on the fast worker.

The desktop advertises automatic delivery with the `VRCXD-Research: poll` header on
`POST /v1/turn`. A new job adds a random 32-character hex `ticket` to the acknowledgement.
While idle the agent checks the same authenticated route every two seconds for up to
150 seconds with `{"allowAi":true,"poll":"<ticket>"}`. No audio is sent in these checks.
Responses have a `state` of `waiting`, `gone` or `ready`. Only `ready` includes `text`, for
playback only. Muting cancels the wait. A brief disconnect pauses it. Older versions can still use
“Hermes status” to collect a pending answer.

It runs where [Hermes](https://hermesagent.com/docs) is installed, best as a user of its own. Each question
starts Hermes in a new temporary home that is deleted afterwards. That home gets your model, VRCXD's MCP
server cut down to the four read-only tools, no memory, and nothing else from your profile. The restriction
that holds even if Hermes ignored this is the MCP token: use one, and never the VRCXD API token.

With **Allow the VRCXD web avatar editor** on at the PC, Hermes can also read the worn avatar's controls:
names, menus and current values. It cannot change them.

1. In **Settings → Integrations** choose **Add for Hermes**, and copy the secret and the endpoint. The
   endpoint must be `https`.
2. Write a profile as JSON, readable only by that user. Secrets go in as they are; `${VAR}` does not work
   here, as Hermes gets only `PATH`, `LANG` and `SSL_CERT_FILE` from the environment. For a private CA set
   `SSL_CERT_FILE`.

   ```json
   {
     "model": { "provider": "custom", "base_url": "https://llm.example.lan/v1", "default": "<model>", "api_key": "<key>" },
     "mcp_servers": {
       "vrcxd": {
         "url": "https://vrcxd.example.lan/1/mcp",
         "headers": { "Authorization": "Bearer vrcxd_mcp_..." }
       }
     }
   }
   ```

   `provider` must be `custom`. That does not make it local: the model at `base_url` sees the questions and
   everything Hermes reads. Hermes asks for a context of at least
   [64,000 tokens](https://hermesagent.com/docs/integrations/providers), so the `llm` container here, with
   16384, does not do.
3. Make a certificate as for the coordinator, set these and run `python3 -m vrcxd_voice.research`:

   | Variable | |
   | --- | --- |
   | `HERMES_CLI` | Path of the `hermes` program |
   | `HERMES_PROFILE` | Path of the JSON profile |
   | `RESEARCH_BIND` | The address to listen on. The port is always 8447 |
   | `RESEARCH_TOKEN` | A token of its own, at least 32 characters |
   | `RESEARCH_CERT`, `RESEARCH_KEY` | Paths of its certificate chain and key |

4. Give the coordinator `ASSISTANT_RESEARCH=https://<address>:8447`, the same `RESEARCH_TOKEN` and
   `RESEARCH_CA`, and restart it. Let only the coordinator reach port 8447.

The question is an argument of the `hermes` process, so other users of that machine can see it while it runs.

What it says:

- “Hermes is not connected.” `ASSISTANT_RESEARCH` is not set.
- “Hermes is still working on the previous question.” There is one at a time.
- “Hermes couldn't verify that.” It was unreachable, failed, took over 105 seconds, or its answer was longer
  than 360 characters. The service answers 503 for all but the first and logs no reason.
- “There's no recent Hermes answer.” An answer is given once, and only within 180 seconds of the question.

“Cancel Hermes” discards the answer. It does not stop the run, so a new question may have to wait for it.

## Development

The tests use fakes: no weights, GPU, network, Hermes or VRChat. They need the packages in
`requirements.txt`.

```sh
python -m unittest discover -s tests -t .
```

`test_controls.py` covers which lines go to the PC. `test_assistant.py`, `test_mcp.py` and `test_research.py` cover the coordinator and the research service. They
do not start Hermes or either TLS listener, so try those by hand after changing them.

To check the coordinator against a real VRCXD API with a fake VRChat account, run this from `server/`:

```sh
VRCXD_E2E_MCP=1 VRCXD_E2E_SQLITE=1 dotnet run --project Testing.E2EHost -- 5399 5398
```

Without `VRCXD_E2E_SQLITE=1` it starts PostgreSQL and Redis through Docker. Once it prints `VRCX_E2E_READY`,
run `python check_mcp.py` from `voice/` in another terminal. It makes an MCP token, calls the four tools,
answers a simulated question and checks that the revoked token stops working. The speech and the model's
replies are simulated.

`requirements*.txt` are generated from the `.in` files; the command is at the top of each.
