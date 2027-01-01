"""A client for VRCXD's stateless Streamable HTTP MCP endpoint on loopback."""

import asyncio
import http.client
import itertools
import json
from collections.abc import Iterator

CONTROLS_TOOL = "get_avatar_controls"
TOOLS = frozenset({"get_voice_context", "get_my_avatars", "get_social_context", CONTROLS_TOOL})
VERSION = "2025-06-18"
MAX_BYTES = 2 * 1024 * 1024


class Unavailable(Exception):
    """Never include response data or credentials in a diagnostic."""


def _events(raw: bytes) -> Iterator[dict]:
    if raw.lstrip().startswith(b"{"):
        yield json.loads(raw)
        return
    lines = []
    for line in [*raw.splitlines(), b""]:
        if line.startswith(b"data:"):
            lines.append(line[5:].removeprefix(b" "))
        elif not line and lines:
            yield json.loads(b"\n".join(lines))
            lines.clear()


def result(raw: bytes, request_id: int) -> dict:
    for message in _events(raw):
        if not isinstance(message, dict) or message.get("jsonrpc") != "2.0":
            raise Unavailable()
        if type(message.get("id")) is not int or message["id"] != request_id:
            continue
        data = message.get("result")
        if "error" in message or not isinstance(data, dict) or data.get("isError"):
            raise Unavailable()
        return data
    raise Unavailable()


class Client:
    def __init__(self, token: str, *, port: int = 5280):
        if not token.startswith("vrcxd_mcp_") or not token.isascii() or not token.isprintable():
            raise ValueError("ASSISTANT_MCP_TOKEN must be a scoped MCP credential")
        self._port = port
        self._token = token
        self._ids = itertools.count(1)
        self._ready = False

    def _send(self, body: dict) -> bytes:
        headers = {"Accept": "application/json, text/event-stream", "Authorization": "Bearer " + self._token,
                   "Content-Type": "application/json"}
        if body["method"] != "initialize":
            headers["MCP-Protocol-Version"] = VERSION
        # The API and the assistant share a host. No proxy, redirect or user-supplied destination.
        conn = http.client.HTTPConnection("127.0.0.1", self._port, timeout=2)
        try:
            conn.request("POST", "/1/mcp", json.dumps(body), headers)
            reply = conn.getresponse()
            if reply.status != (200 if "id" in body else 202):
                raise Unavailable()
            raw = reply.read(MAX_BYTES + 1)
            if len(raw) > MAX_BYTES:
                raise Unavailable()
            return raw
        finally:
            conn.close()

    def _rpc(self, method: str, params: dict) -> dict:
        request_id = next(self._ids)
        raw = self._send({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params})
        return result(raw, request_id)

    def _call(self, tool: str, arguments: dict) -> dict:
        if tool not in TOOLS or "account" in arguments:
            raise ValueError("invalid scoped lookup")
        if not self._ready:
            handshake = self._rpc("initialize", {
                "protocolVersion": VERSION, "capabilities": {},
                "clientInfo": {"name": "vrcxd-assistant", "version": "1"},
            })
            if handshake.get("protocolVersion") != VERSION or "tools" not in handshake.get("capabilities", {}):
                raise Unavailable()
            self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            self._ready = True
        reply = self._rpc("tools/call", {"name": tool, "arguments": arguments})
        data = reply.get("structuredContent")
        if data is None:
            data = json.loads(reply["content"][0]["text"])
        if not isinstance(data, dict):
            raise Unavailable()
        return data

    async def call(self, tool: str, **arguments) -> dict:
        return await asyncio.to_thread(self._call, tool, arguments)
