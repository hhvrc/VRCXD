"""One paired PC per service. Only fixed, read-only tools reach the local VRCXD API."""

import asyncio
import base64
import hmac
import http.client
import json
import logging
import os
import re
import ssl
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import urlsplit

from .research import Pending
from .context import clean, collect, pack, validate
from .controls import PREFACE, catalogue_names, explicit, mentions, spelled
from .mcp import CONTROLS_TOOL, Client, Unavailable
from .matcher import normalize
from .protocol import DIALOGUE, BadRequest, _object, parse_rehearsal

log = logging.getLogger("assistant")
LIMIT = 1680000


def parse_turn(body):
    data = _object(body)
    if set(data) == {"allowAi", "poll"} and data["allowAi"] is True:
        if isinstance(data["poll"], str) and re.fullmatch("[0-9a-f]{32}", data["poll"]):
            return data["poll"], False, False
        raise BadRequest("invalid ticket")
    if data.pop("allowAi", False) is not True or type(data.get("speak")) is not bool:
        raise BadRequest("consent required")
    speak = data.pop("speak")
    heard = data.pop("includeHeard", False)
    if type(heard) is not bool:
        raise BadRequest("invalid transcript flag")
    avatar = data.pop("liveAvatar", None)
    continuation = data.pop("continuation", False)
    if type(continuation) is not bool:
        raise BadRequest("invalid continuation")
    parse_rehearsal(json.dumps(data).encode())
    if continuation:
        data["continuation"] = True
    if avatar is not None:
        if (not isinstance(avatar, dict) or set(avatar) != {"name", "toggleLabels", "switchEnabled"}
                or type(avatar["switchEnabled"]) is not bool
                or not isinstance(avatar["name"], str) or len(avatar["name"]) > 96
                or not isinstance(avatar["toggleLabels"], list) or len(avatar["toggleLabels"]) > 48
                or any(not isinstance(label, str) or len(label) > 32 for label in avatar["toggleLabels"])):
            raise BadRequest("invalid avatar snapshot")
        data["liveAvatar"] = {"name": clean(avatar["name"]), "switchEnabled": avatar["switchEnabled"],
                              "toggleLabels": [clean(label) for label in avatar["toggleLabels"] if clean(label)]}
    return data, speak, heard


class Services:
    def __init__(self):
        self.token = os.environ["VOICE_TOKEN"]
        credential = os.environ["ASSISTANT_MCP_TOKEN"]
        if len(self.token) < 32 or self.token == credential:
            raise ValueError("separate credentials required")
        if os.environ.get("ASSISTANT_SHARE_CONTEXT") != "1":
            raise ValueError("choose a trusted worker before sharing context")
        self.worker_token = os.environ.get("ASSISTANT_WORKER_TOKEN", self.token)
        if len(self.worker_token) < 32 or self.worker_token == credential:
            raise ValueError("invalid worker credential")
        port = int(os.environ.get("ASSISTANT_MCP_PORT", "5280"))
        if not 1 <= port <= 65535:
            raise ValueError("invalid MCP port")
        self.mcp = Client(credential, port=port)
        self.research = None
        self.auto_research = os.environ.get("ASSISTANT_AUTO_RESEARCH") == "1"
        if url := os.environ.get("ASSISTANT_RESEARCH"):
            self.research = Pending(url, os.environ["RESEARCH_TOKEN"], os.environ["RESEARCH_CA"])
        self.worker = urlsplit(os.environ["ASSISTANT_WORKER"])
        self.loopback = self.worker.scheme == "http" and self.worker.hostname in ("127.0.0.1", "::1")
        if (not self.worker.hostname or self.worker.scheme != "https" and not self.loopback
                or self.worker.username is not None or self.worker.path not in ("", "/")
                or self.worker.query or self.worker.fragment):
            raise ValueError("HTTPS or numeric loopback worker required")
        self.tls = ssl.create_default_context(cafile=os.environ.get("ASSISTANT_CA"))
        self.connection = None

    def _request(self, endpoint, body, deadline):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError()
        if self.connection is None:
            if self.loopback:
                self.connection = http.client.HTTPConnection(self.worker.hostname, self.worker.port, timeout=remaining)
            else:
                self.connection = http.client.HTTPSConnection(
                    self.worker.hostname, self.worker.port, context=self.tls, timeout=remaining)
        conn = self.connection
        conn.timeout = remaining
        if conn.sock:
            conn.sock.settimeout(remaining)
        try:
            # The independent speech service uses the desktop playback credential.
            token = self.token if endpoint == "speak" else self.worker_token
            headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
            if endpoint.startswith("dialogue/"):
                headers["VRCXD-Dialogue"] = endpoint.split("/")[1]
                endpoint = "route"
            if endpoint == "route_research":
                headers["VRCXD-Research"] = "available"
                endpoint = "route"
            conn.request("POST", "/v1/" + endpoint, json.dumps(body), headers)
            response = conn.getresponse()
            if response.status != 200:
                raise ValueError("worker unavailable")
            data = response.read(LIMIT + 1)
            if len(data) > LIMIT:
                raise ValueError("response too large")
            return data
        except Exception:
            self.close()
            raise

    def close(self):
        if self.connection:
            self.connection.close()
            self.connection = None

    async def dialogue(self, state, text, deadline):
        decision = await self.infer("dialogue/" + state, {"text": text, "allowAi": True}, deadline)
        if decision not in [{"intent": value} for value in DIALOGUE[state]]:
            raise ValueError("invalid dialogue decision")
        return decision["intent"]

    async def infer(self, endpoint, body, deadline):
        raw = await asyncio.to_thread(self._request, endpoint, body, deadline)
        return raw if endpoint == "speak" else json.loads(raw)


_CLAIM = re.compile(
    r"\b(?:i(?:ll|ve| will| have| am|m| can)?|we(?:ll|ve)?|you(?:ve| have)?(?= (?:just |already )?(?:toggled|switched|changed|typed|sent|posted)\b)) "
    r"(?:(?:just|already|successfully|now|going to) )*"
    r"(?:(?:typ(?:e|ed|ing)|writ(?:e|ing)|wrote|send|sent|post(?:ed)?|draft(?:ed)?)\b.{0,100}\b(?:chat ?box|text ?box)\b|"
    r"(?:toggl(?:e|ed|ing)|switch(?:ed|ing)?|chang(?:e|ed|ing)|turn(?:ed|ing)? (?:on|off)|launch(?:ed|ing)?|clos(?:e|ed|ing)) "
    r"(?:your |the |my |to )?(?:avatar|vr ?chat|game|outfit|switch)\b|toggled\b)"
)


def grounded(text):
    if _CLAIM.search(normalize(text)):
        return "I didn't run a game command. Nothing was sent to VRChat."
    return text


WATCH = re.compile(r"\b(?:(?:tell|ping|notify|remind|alert|let) me(?: know)? (?:when|if|whenever)|"
                   r"(?:set|create) (?:a |an )?(?:watch|alert|reminder)|si fra (?:når|hvis)|varsle meg)\b")
FAILURES = (OSError, ValueError, LookupError, TypeError, http.client.HTTPException, Unavailable)


class Assistant:
    def __init__(self, services):
        self.services = services
        self.previous = None
        self.scene = None

    async def question(self, transcript, deadline, automatic=False, avatar=None):
        now = time.monotonic()
        question = clean(transcript)[:600]
        previous = None
        state = "fresh"
        history = ""
        if self.scene:
            state = "scene"
            history = self.scene[0] + " / " + self.scene[1]
        elif self.previous and now - self.previous[0] < 60:
            _, history, state = self.previous
        prompt = f"Previous exchange: {history[:380]}\nCurrent utterance: {question}" if history else question
        intent = await self.services.dialogue(state, prompt, deadline)
        subject = question[:100]
        if intent == "fiction":
            self.scene = self.scene or (question[:130], "", now)
        elif self.scene:
            # Leaving fiction cannot turn the same line into a command or disclose account data.
            self.scene = None
            if intent == "leave_scene":
                question = "Briefly acknowledge returning to normal conversation."
        elif intent == "chat_followup":
            last_question, _, last_answer = history.partition(" / ")
            question = (f"Answer the follow-up, continuing the topic.\nUser: {last_question}\n"
                        f"Assistant: {last_answer}\nUser: {question}\nAssistant:")
        elif intent in ("contextual_lookup", "extend_research"):
            previous = history
            question = f"Previous exchange: {history}\nCurrent question: {question}"
        self.previous = None
        infer = self.services.infer
        pending = self.services.research
        offer = automatic and self.services.auto_research is True and pending and pending.available()
        if intent == "extend_research" and offer:
            plan = {"research": True}
        elif self.scene:
            setup, last, _ = self.scene
            dialogue = "User: " + last.replace(" / ", "\nAssistant: ", 1) + "\n" if last else ""
            question = (f"Reply in character to the latest line. Fictional scene: {setup}\n"
                        "Respond only with your next line. Do not repeat previous dialogue.\n"
                        f"{dialogue}User: {question[:420]}\nAssistant:")
            plan = {"reads": []}
        elif intent in ("chat_followup", "leave_scene", "unrelated_question"):
            plan = {"reads": []}
        else:
            plan = await infer("route_research" if offer else "route", {"text": question, "allowAi": True}, deadline)
        if offer and plan == {"research": True} and plan["research"] is True:
            text = pending.handle(clean(transcript)[:600], True, previous)
            log.info("route=research")
            return text, pending.ticket
        facts = []
        reads = validate(plan)
        for read in reads:
            # The planner chooses a source. It cannot introduce a person into the conversation.
            if read["name"] and normalize(read["name"]) not in normalize(question):
                log.warning("Rejected unmentioned subject")
                raise ValueError("unmentioned subject")
        for read in reads:
            data = await collect(read, self.services.mcp.call)
            if avatar and read["source"] == "avatars":
                # A profile or recent list can lag a change already visible in the game.
                data["data"].pop("current", None)
                for item in (data["data"].get("avatars") or {}).get("items", []):
                    item.pop("isCurrent", None)
            if len(pack(data)) > 2850:
                raise ValueError("projection too large")
            facts.append(data)
        if avatar and not self.scene and (not facts or any(r["source"] == "avatars" for r in reads)):
            snapshot = {"liveAvatar": avatar.copy()}
            while snapshot["liveAvatar"]["toggleLabels"] and len(json.dumps([*facts, snapshot], ensure_ascii=False)) > 5990:
                snapshot["liveAvatar"]["toggleLabels"] = snapshot["liveAvatar"]["toggleLabels"][:-1]
            if len(json.dumps([*facts, snapshot], ensure_ascii=False)) <= 6000:
                facts.append(snapshot)
        answer = await infer("answer", {"text": question, "facts": facts, "allowAi": True}, deadline)
        text = clean(answer["text"])
        if not text or len(text) > 360:
            raise ValueError("invalid answer")
        if not self.scene:
            text = grounded(text)
        exchange = subject + " / " + text[:250]
        if self.scene:
            self.scene = self.scene[0], exchange, time.monotonic()
        else:
            self.previous = time.monotonic(), exchange, "lookup" if reads else "chat"
        log.info("route=quick reads=%d", len(reads))
        return text, None

    async def names_a_control(self, words, transcript, avatar):
        """“Jacket”, “hair 3” or “hide the wings”: a request only if the avatar has such a control.
        The snapshot knows some switches, the catalogue also sliders, selectors and the user's own names."""
        asked = mentions(words, transcript)
        if not asked or not avatar:
            return False
        if asked & spelled(avatar["toggleLabels"]):
            return True
        try:
            async with asyncio.timeout(0.6):
                offset = 0
                # Selectors and sliders come after the switches, so a large avatar's are on a later page.
                for _ in range(3):
                    page = await self.services.mcp.call(CONTROLS_TOOL, limit=200, offset=offset)
                    if asked & catalogue_names(page):
                        return True
                    following = page["controls"].get("nextOffset")
                    if type(following) is not int or following <= offset:
                        break
                    offset = following
                return False
        except FAILURES as error:
            # An older server or a PC that does not share its controls. The line is still conversation.
            log.info("No live controls (%s)", type(error).__name__)
            return False

    def poll(self, ticket):
        pending = self.services.research
        if not pending:
            return {"state": "gone"}
        delivered = pending.delivered
        result = pending.poll(ticket)
        if result["state"] == "ready":
            result = {**result, "text": grounded(result["text"])}
        if result["state"] == "ready" and not delivered and not self.scene:
            self.previous = time.monotonic(), pending.subject[:100] + " / " + result["text"][:250], "research"
        return result

    async def turn(self, clip, speak, include_heard=False, automatic=False):
        start = time.monotonic()
        deadline = start + 4.2
        infer = self.services.infer
        clip = dict(clip)
        avatar = clip.pop("liveAvatar", None)
        continuation = clip.pop("continuation", False)
        transcript = (await infer("rehearse", clip, deadline))["transcript"]
        if not transcript:
            return {"transcript": None}
        words = PREFACE.sub("", normalize(transcript))
        if continuation and words in ("stop", "cancel", "never mind", "nevermind", "thats all", "stop listening"):
            self.previous = self.scene = None
            return {"transcript": None}
        recognized = time.monotonic()
        ticket = None
        if self.scene and recognized - self.scene[2] >= 60:
            self.scene = None
        previous = None
        if self.previous and recognized - self.previous[0] < 60:
            previous = self.previous[1]
        in_scene = self.scene is not None
        if not in_scene and (words.startswith("ask hermes ") or words in (
                "hermes status", "hermes cancel", "cancel hermes")):
            self.previous = None
            pending = self.services.research
            if words.startswith("ask hermes "):
                question = words.removeprefix("ask hermes ")
            else:
                question = "status" if words == "hermes status" else "cancel"
            if pending:
                old = pending.ticket
                if question == "status" and old and not pending.delivered:
                    result = self.poll(old)
                    text = result.get("text") or pending.handle(question)
                else:
                    text = pending.handle(question, automatic, previous if self.services.auto_research is True else None)
                if automatic and pending.ticket != old:
                    ticket = pending.ticket
            else:
                text = "Hermes is not connected."
        elif not self.scene and WATCH.search(words):
            self.previous = None
            text = "I can't register alerts yet. No alert was set."
        elif not self.scene and (explicit(words, transcript) or not continuation
                                 and await self.names_a_control(words, transcript, avatar)):
            # A follow-up without the trigger is read-only on the PC, so a bare name stays conversation.
            self.previous = None
            return {"transcript": transcript}
        else:
            try:
                async with asyncio.timeout(max(0, deadline - time.monotonic())):
                    text, ticket = await self.question(transcript, deadline, automatic, avatar)
            except FAILURES as error:
                self.previous = None
                log.warning("Question failed (%s)", type(error).__name__)
                text = "I couldn't get a reply." if self.scene else "I couldn't verify that in VRCXD."
        answered = time.monotonic()
        audio = None
        if speak:
            try:
                pcm = await infer("speak", {"voice": "af_heart", "text": text}, deadline)
                if 0 < len(pcm) <= 1680000 and len(pcm) % 2 == 0:
                    audio = base64.b64encode(pcm).decode()
            except FAILURES:
                log.warning("Synthesis unavailable")
        log.info("ms recognition=%d question=%d synthesis=%d",
                 (recognized-start)*1000, (answered-recognized)*1000, (time.monotonic()-answered)*1000)
        reply = {"text": text, "pcm": audio}
        if ticket:
            reply["ticket"] = ticket
        if include_heard and not in_scene and not self.scene:
            reply["heard"] = transcript
        return reply


class TurnHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        if self.path != "/v1/turn":
            return self.send_error(404)
        if not hmac.compare_digest(self.headers.get("Authorization", "").encode(),
                                   b"Bearer " + self.server.assistant.services.token.encode()):
            return self.send_error(401)
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if not 0 < length <= 350000:
                return self.send_error(413)
            clip, speak, heard = parse_turn(self.rfile.read(length))
        except (BadRequest, ValueError):
            return self.send_error(400)
        try:
            assistant = self.server.assistant
            if isinstance(clip, str):
                result = assistant.poll(clip)
            else:
                automatic = self.headers.get("VRCXD-Research") == "poll"
                result = asyncio.run(assistant.turn(clip, speak, heard, automatic))
            body = json.dumps(result).encode()
        except Exception as error:
            log.warning("Assistant failed (%s)", type(error).__name__)
            return self.send_error(503)
        finally:
            self.server.assistant.services.close()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Server(HTTPServer):
    # One paired microphone stream. Bound the handshake as well as the body.
    def get_request(self):
        sock, addr = super().get_request()
        sock.settimeout(8)
        return self.tls.wrap_socket(sock, server_side=True), addr


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO)
    with Server((os.environ["ASSISTANT_BIND"], 8444), TurnHandler) as server:
        server.assistant = Assistant(Services())
        server.tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        server.tls.load_cert_chain(os.environ["ASSISTANT_CERT"], os.environ["ASSISTANT_KEY"])
        server.serve_forever()
