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
from .mcp import Client, Unavailable
from .matcher import normalize
from .protocol import BadRequest, _object, parse_rehearsal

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
    parse_rehearsal(json.dumps(data).encode())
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

    async def infer(self, endpoint, body, deadline):
        raw = await asyncio.to_thread(self._request, endpoint, body, deadline)
        return raw if endpoint == "speak" else json.loads(raw)


ACTION = re.compile(r"^(?:(?:can|could|would) you )?(?:please )?(?:toggle|draft chatbox|set eye height|take a photo|take a picture|shortcut|join|wear|change|switch|launch|start|close|quit|"
                    r"save|load|put on|put me|mute|unmute|cancel|confirm|undo|forget|remember|open|take me|"
                    r"swap|use my avatar|exit vrchat|do not disturb|turn on|turn off|ta på|bytt|"
                    r"i feel|im feeling|i am feeling|im bored|can you hear me|test)\b")
WATCH = re.compile(r"\b(?:(?:tell|ping|notify|remind|alert|let) me(?: know)? (?:when|if|whenever)|"
                   r"(?:set|create) (?:a |an )?(?:watch|alert|reminder)|si fra (?:når|hvis)|varsle meg)\b")
FAILURES = (OSError, ValueError, LookupError, TypeError, http.client.HTTPException, Unavailable)

# A previous answer can otherwise become the planner's source for a completely new question.
PREFACE = re.compile(r"^(?:(?:hey|hi|hello|please|ok|okay|hei|claude) )+")
FOLLOW_UP = re.compile(
    r"^(?:and|but|why$|how so|what about|how about|what else|who else|continue|go on|tell me more|"
    r"keep going|say more|elaborate|explain further|yesterday|last week|last month)\b|"
    r"\b(?:he|she|him|her|his|hers|they|them|their|those|that one|the other one|the first one|the second one)\b|"
    r"\b(?:about|explain|does|did|is|was|mean|meant|repeat) (?:that|it|this)\b"
)
# A fragment like "and Germany?" inherits a conversational topic. An explicit
# switch to game data or a full new question still goes through the planner.
NEW_TOPIC = re.compile(
    r"^(?:and|but) (?:who|where|what|how|when|which|can|could|is|are|did|do)\b|"
    r"\b(?:vr ?chat|vrcxd|online|joinable|friends?|lobby|avatars?|playtime|instance|visits?|my|our)\b"
)
SCENE = re.compile(
    r"^(?:(?:can|could|would|will) (?:we|you) |lets |i want (?:you )?to |do you want to |wanna )?"
    r"(?:please )?(?:(?:start|begin|do) )?(?:(?:a|some|a bit of) )?"
    r"(?:(?:romantic|fantasy|adult|sexual|erotic) )?"
    r"(?:role ?play|rp|r p|pretend (?:to be|you|we)|act as|play the role of|imagine (?:we|you))\b"
)
END_SCENE = re.compile(r"^(?:(?:end|exit|stop|leave|quit) (?:the )?(?:role ?play|rp|r p|scene)|back to (?:normal|vr ?chat)|out of character)$")


class Assistant:
    def __init__(self, services):
        self.services = services
        self.previous = None
        self.scene = None

    async def question(self, transcript, deadline, automatic=False):
        now = time.monotonic()
        question = clean(transcript)[:600]
        previous = None
        words = PREFACE.sub("", normalize(question))
        subject = question[:100]
        chat_followup = False
        new_topic = NEW_TOPIC.search(words)
        if self.previous and now - self.previous[0] < 60 and FOLLOW_UP.search(words):
            previous = self.previous[1]
            chat_followup = self.previous[2] == "chat" and not new_topic
            if chat_followup:
                last_question, _, last_answer = previous.partition(" / ")
                if words.startswith(("and ", "what about ", "how about ")):
                    subject = last_question
                question = (f"Answer the follow-up, continuing the topic.\nUser: {last_question}\n"
                            f"Assistant: {last_answer}\nUser: {question}\nAssistant:")
            elif new_topic and words.startswith(("and ", "but ")):
                previous = None
            else:
                question = f"Previous exchange: {previous}\nCurrent question: {question}"
        self.previous = None
        infer = self.services.infer
        pending = self.services.research
        offer = automatic and self.services.auto_research is True and pending and pending.available()
        if self.scene:
            setup, last, _ = self.scene
            question = f"Fictional scene: {setup}\nLast exchange: {last}\nCurrent line: {question[:480]}"
            plan = {"reads": []}
        elif chat_followup:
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
            if len(pack(data)) > 2850:
                raise ValueError("projection too large")
            facts.append(data)
        answer = await infer("answer", {"text": question, "facts": facts, "allowAi": True}, deadline)
        text = clean(answer["text"])
        if not text or len(text) > 360:
            raise ValueError("invalid answer")
        exchange = subject + " / " + text[:250]
        if self.scene:
            self.scene = self.scene[0], exchange, time.monotonic()
        else:
            self.previous = time.monotonic(), exchange, "lookup" if reads else "chat"
        log.info("route=quick reads=%d", len(reads))
        return text, None

    def poll(self, ticket):
        pending = self.services.research
        if not pending:
            return {"state": "gone"}
        delivered = pending.delivered
        result = pending.poll(ticket)
        if result["state"] == "ready" and not delivered and not self.scene:
            self.previous = time.monotonic(), pending.subject[:100] + " / " + result["text"][:250], "research"
        return result

    async def turn(self, clip, speak, include_heard=False, automatic=False):
        start = time.monotonic()
        deadline = start + 4.2
        infer = self.services.infer
        transcript = (await infer("rehearse", clip, deadline))["transcript"]
        if not transcript:
            return {"transcript": None}
        words = PREFACE.sub("", normalize(transcript))
        recognized = time.monotonic()
        ticket = None
        if self.scene and recognized - self.scene[2] >= 60:
            self.scene = None
        if not self.scene and SCENE.match(words):
            self.previous = None
            self.scene = clean(transcript)[:130], "", recognized
        previous = None
        if self.previous and recognized - self.previous[0] < 60:
            previous = self.previous[1]
        resume = previous and self.previous[2] == "research" and words in ("continue", "go on", "tell me more", "keep going")
        # Scene dialogue is never a shortcut, even if it sounds exactly like one.
        if self.scene:
            include_heard = False
        if self.scene and END_SCENE.fullmatch(words):
            self.scene = None
            text = "Roleplay ended."
        elif not self.scene and (resume or words.startswith("ask hermes ") or words in (
                "hermes status", "hermes cancel", "cancel hermes")):
            self.previous = None
            pending = self.services.research
            if resume:
                question = words
            elif words.startswith("ask hermes "):
                question = words.removeprefix("ask hermes ")
            else:
                question = "status" if words == "hermes status" else "cancel"
            if pending:
                old = pending.ticket
                if question == "status" and old and not pending.delivered:
                    result = self.poll(old)
                    text = result.get("text") or pending.handle(question)
                else:
                    text = pending.handle(question, automatic, previous if resume or self.services.auto_research is True else None)
                if automatic and pending.ticket != old:
                    ticket = pending.ticket
            else:
                text = "Hermes is not connected."
        elif not self.scene and WATCH.search(words):
            self.previous = None
            text = "I can't register alerts yet. No alert was set."
        elif not self.scene and ACTION.match(words):
            self.previous = None
            return {"transcript": transcript}
        else:
            try:
                async with asyncio.timeout(max(0, deadline - time.monotonic())):
                    text, ticket = await self.question(transcript, deadline, automatic)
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
        if include_heard:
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
