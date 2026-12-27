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
from datetime import datetime
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import urlsplit

from . import history, live
from .dialogue import Dialogue
from .mcp import Client, Unavailable
from .matcher import normalize
from .protocol import BadRequest, _object, parse_rehearsal

log = logging.getLogger("assistant")
LIMIT = 1680000


def parse_turn(body):
    data = _object(body)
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
        self.mcp = Client(credential)
        self.worker = urlsplit(os.environ["ASSISTANT_WORKER"])
        if self.worker.scheme != "https" or not self.worker.hostname:
            raise ValueError("HTTPS worker required")
        self.tls = ssl.create_default_context(cafile=os.environ.get("ASSISTANT_CA"))
        self.connection = None

    def _request(self, endpoint, body, deadline):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError()
        if self.connection is None:
            self.connection = http.client.HTTPSConnection(
                self.worker.hostname, self.worker.port, context=self.tls, timeout=remaining)
        conn = self.connection
        conn.timeout = remaining
        if conn.sock:
            conn.sock.settimeout(remaining)
        try:
            headers = {"Authorization": "Bearer " + self.token, "Content-Type": "application/json"}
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


ACTION = re.compile(r"^(?:(?:can|could|would) you )?(?:please )?(?:join|wear|change|switch|launch|start|close|quit|"
                    r"save|load|put on|put me|mute|unmute|cancel|confirm|undo|forget|remember|open|take me|"
                    r"swap|use my avatar|exit vrchat|do not disturb|turn on|turn off|ta på|bytt|who joined|"
                    r"i feel|im feeling|i am feeling|im bored|can you hear me|test)\b")
WATCH = re.compile(r"\b(?:(?:tell|ping|notify|remind|alert|let) me(?: know)? (?:when|if|whenever)|"
                   r"(?:set|create) (?:a |an )?(?:watch|alert|reminder)|si fra (?:når|hvis)|varsle meg)\b")
FAILURES = (OSError, ValueError, LookupError, TypeError, http.client.HTTPException, Unavailable)


class Assistant:
    def __init__(self, services):
        self.services = services
        self.dialogue = Dialogue()

    async def lookup(self, intent, name):
        call = self.services.mcp.call
        answer = await live.lookup(intent, name, call)
        if answer:
            return answer
        names = []

        async def social(kind, arguments):
            if kind not in history.KINDS:
                raise ValueError("invalid social context")
            offset = datetime.now().astimezone().utcoffset()
            data = await call("get_social_context", kind=kind, utcOffsetMinutes=int(offset.total_seconds() / 60),
                              **arguments)
            for row in (data.get("result") or {}).get("rows", []):
                if display := live.name_of(row):
                    names.append(display)
            return data

        text = await history.lookup(intent, name, social)
        if not text:
            raise Unavailable()
        spoken = sorted({n for n in names if n in text}, key=text.index)
        return live.Answer(text, spoken[:4], ambiguous="Which one?" in text)

    async def turn(self, clip, speak, include_heard=False):
        start = time.monotonic()
        deadline = start + 4.2
        infer = self.services.infer
        transcript = (await infer("rehearse", clip, deadline))["transcript"]
        if not transcript:
            return {"transcript": None}
        words = re.sub(r"^(?:(?:hey|hi|hello|please|ok|okay|hei|claude) )+", "", normalize(transcript))
        recognized = time.monotonic()
        resolved = self.dialogue.resolve(words)
        if WATCH.search(words):
            self.dialogue.clear()
            intent, name = "watch", ""
        elif resolved:
            intent, name = resolved
        elif self.dialogue.ambiguity:
            intent, name = "clarify", ""
        elif ACTION.match(words) or words in {"hello", "hi", "hey", "hei"}:
            self.dialogue.clear()
            return {"transcript": transcript}
        else:
            previous = self.dialogue.context()
            question = f"Previous intent: {previous}\nCurrent: {transcript[:800]}" if previous else transcript[:800]
            try:
                route = await infer("route", {"text": question, "allowAi": True}, deadline)
                intent, name = route["intent"], route["name"]
            except FAILURES:
                intent, name = "unavailable", ""
        if intent == "command":
            self.dialogue.clear()
            return {"transcript": transcript}
        routed = time.monotonic()
        if intent == "watch":
            text = "I can't register alerts yet. No alert was set."
        elif intent == "clarify":
            text = "Who do you mean?"
        elif intent in ("chat", "unavailable"):
            previous = self.dialogue.context()
            self.dialogue.clear()
            text = "I couldn't get a reply from the language model."
            if intent == "chat":
                try:
                    prompt = f"Previous VRChat topic: {previous}\nCurrent: {transcript}" if previous else transcript
                    text = (await infer("answer", {"text": prompt[:1024], "allowAi": True}, deadline))["text"]
                except FAILURES:
                    pass
        else:
            try:
                async with asyncio.timeout_at(asyncio.get_running_loop().time() + max(0, deadline - time.monotonic())):
                    answer = await self.lookup(intent, name)
                text = answer.text
                if answer.ambiguous:
                    self.dialogue.ask(intent, answer.people)
                else:
                    self.dialogue.remember(intent, name, answer.people, answer.room)
            except FAILURES as error:
                self.dialogue.clear()
                log.warning("Lookup failed (%s)", type(error).__name__)
                text = "I couldn't verify that in VRCXD."
        answered = time.monotonic()
        audio = None
        if speak:
            try:
                pcm = await infer("speak", {"voice": "af_heart", "text": text}, deadline)
                if 0 < len(pcm) <= 1680000 and len(pcm) % 2 == 0:
                    audio = base64.b64encode(pcm).decode()
            except FAILURES:
                log.warning("Synthesis unavailable")
        log.info("ms recognition=%d routing=%d answer=%d synthesis=%d",
                 (recognized-start)*1000, (routed-recognized)*1000,
                 (answered-routed)*1000, (time.monotonic()-answered)*1000)
        reply = {"text": text, "pcm": audio}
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
            result = asyncio.run(self.server.assistant.turn(clip, speak, heard))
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
