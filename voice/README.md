# Voice worker

Recognizes commands and optionally answers spoken questions. The agent on the PC that runs
VRChat talks to it over HTTPS. The default worker runs independently of VRCXD. Command
recognition returns only an offered ID. Conversation returns only spoken text. An optional
[paired assistant](#paired-assistant) adds read-only VRCXD lookups. What the commands do and how to
set up the PC is in [docs/voice.md](../docs/voice.md).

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
| Hosted language model | [env/hosted.env](env/hosted.env) | what you said and the command list, with `allowAi` |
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

`POST /v1/answer` requires the same bearer token and exactly
`{"allowAi":true,"text":"Why is the sky blue?"}`. It sends the single question (up to 1024
characters) to the configured language model without any tools or command list. It returns
`{"text":"..."}` (up to 360 characters). A hosted model receives the question. The worker
does not keep conversation history.

`POST /v1/rehearse` takes exactly `audio` and `language` and answers `{"transcript": "..."}` or
`{"transcript": null}`, to see how a phrase is heard while setting up. It never asks the language model.

Anything but a 200 is a failure and not "not understood". The body is `{"error": "..."}`:

| Status | Meaning |
| --- | --- |
| 400, 413 | The request breaks the rules above |
| 401 | No token or a wrong one |
| 429 | `VOICE_CONCURRENCY` and `VOICE_QUEUE` are used up; `Retry-After` says when to try again |
| 500, 503 | Recognition failed, a service is unreachable, or `VOICE_TIMEOUT_SECONDS` passed |
| 502 | From Caddy: the worker is not running or still loads its model |

`GET /ready` needs no token and answers `{"ready": true}` once speech can be recognised. It does not
cover the language model: `docker compose ps` shows that one's health.

## Privacy

Recordings and transcripts exist in memory only while a command is handled. They are never written or
logged; the log has a request's status, the step that answered and the time it took. The containers are
read-only, and the language model runs without its web page, slot view and prompt logs. It keeps the
last prompt, with what was said, in its own memory until the next one or a restart. ONNX Runtime's and
the Hugging Face client's telemetry are switched off. What a hosted service keeps is up to that service.

## Settings

| Variable | Default | |
| --- | --- | --- |
| `VOICE_TOKEN` | required | At least 32 characters |
| `VOICE_DEVICE` | `cpu` | `cuda` in `docker-compose.gpu.yml` |
| `VOICE_COMPUTE_TYPE` | `int8`, on CUDA `int8_float16` | CTranslate2's compute type |
| `VOICE_CPU_THREADS` | `0` | 0 lets CTranslate2 choose |
| `VOICE_WHISPER` | `small` | The directory under `models/`; without Docker `VOICE_WHISPER_DIR`, its path |
| `VOICE_LANGUAGES` | `en,no` | What `auto` chooses between |
| `VOICE_CONCURRENCY`, `VOICE_QUEUE` | `1`, `2` | Commands handled at once, and waiting |
| `VOICE_TIMEOUT_SECONDS` | `15` | For one command, waiting included |
| `VOICE_STT_URL`, `_MODEL`, `_API_KEY`, `_HOSTED_CONSENT` | none | A transcription service, up to `/v1`, instead of Whisper here |
| `VOICE_LLM_URL`, `_MODEL`, `_API_KEY`, `_HOSTED_CONSENT` | none | The language model, up to `/v1` |
| `VOICE_GPU` | `0` | Which card, as `nvidia-smi` numbers them |
| `VOICE_HOST`, `VOICE_PORT` | `127.0.0.1`, `8090` | Without Docker only |

A transcription service has to offer OpenAI's `/audio/transcriptions`. With `language` set to `auto` it
decides on the language by itself; `VOICE_LANGUAGES` then counts only when it names a single one. A language
model service has to offer `/chat/completions` with `json_schema` response formats, `temperature` 0 and
`max_completion_tokens`. Reasoning models that refuse a temperature do not work.

## Development

The tests use fakes: no weights, GPU or network.

```sh
python -m unittest discover -s tests -t .
```

`requirements*.txt` are generated from the `.in` files; the command is at the top of each.

## Paired assistant

For a single private installation, run `python3 -m vrcxd_voice.assistant` from this directory
beside the VRCXD API with Python 3.13 or later. The assistant uses the standard library.
The inference worker can stay on a different machine with the GPU. No GPU driver or model
belongs in the API process.

- Deploy the API with the MCP token migration first and enable `VRCX__MCP__ENABLED=true`.
  In Settings → Integrations create a paired voice credential for this account. Store the
  one-time secret as `ASSISTANT_MCP_TOKEN` in the assistant service's private environment.
  Remove the old API token and account selector from that service. Restart the assistant
  after rotating its credential. The API on loopback port 5280 resolves the account and
  permits only `get_voice_context`, `get_my_avatars` and `get_social_context`.
- Set `VOICE_TOKEN` to the dedicated
  token shared with the paired PC and worker. Anyone with this voice token can ask about
  the paired account. Never share this deployment or its token across users.
- Set `ASSISTANT_BIND` to a private address and `ASSISTANT_CERT` and `ASSISTANT_KEY` to
  the TLS certificate chain and key paths. Restrict port 8444 to the trusted reverse proxy.
  Route only `POST /v1/turn` there, validating the upstream certificate and preserving
  Authorization and Content-Length. The example worker Caddyfile alone has no assistant.
- Set `ASSISTANT_WORKER` to the inference HTTPS origin, with `ASSISTANT_CA` for a private CA.
  It must serve `/v1/rehearse`, `/v1/route`, `/v1/answer` and optionally `/v1/speak`.
  The latter accepts the Heart request described in the agent guide. Keep speech and
  inference private if the replies should stay on your network.
- In the tray, enable open-ended questions and contextual replies for the paired account.
  A 404 from a worker without the assistant falls back to ordinary transcription.

The request holds `audio` and `language` as for rehearsal, `allowAi: true` and a boolean
`speak`. The response is either a transcript for PC handling or an answer with `text`
and optional base64 PCM in `pcm`. With `includeHeard: true`, a reply can include the
transcript in `heard` so a configured PC phrase takes precedence. The assistant uses the previous question for up to
60 seconds to resolve follow-ups. The router sees questions, never the API token or query
results. The synthesizer receives the spoken answer. Confirmation prompts and account
actions still go through the agent's session checks.

### Check the connection on a development machine

From `server/`, set `VRCXD_E2E_MCP=1` and run
`dotnet run --project Testing.E2EHost -- 5399 5398`. Set `VRCXD_E2E_SQLITE=1` as well
to use SQLite. Otherwise the host starts PostgreSQL and Redis through Docker. When the
host prints `VRCX_E2E_READY`, run `python check_mcp.py` from `voice/` in another terminal.
This uses a fake VRChat account and a simulated transcript. It checks all three tools,
a contextual answer and revocation without a microphone, model or live VRChat connection.
