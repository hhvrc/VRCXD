"""Check the assistant against Testing.E2EHost on loopback with VRCXD_E2E_MCP=1."""

import http.client
import json
import unittest
from types import SimpleNamespace
from unittest.mock import AsyncMock

from vrcxd_voice.assistant import Assistant
from vrcxd_voice.mcp import Client, Unavailable


class HostTest(unittest.IsolatedAsyncioTestCase):
    def manage(self, method, suffix="", body=None):
        conn = http.client.HTTPConnection("127.0.0.1", 5399, timeout=10)
        try:
            conn.request(method, "/1/accounts/usr_e2e_me/mcp-tokens" + suffix,
                         json.dumps(body) if body else None,
                         {"VrcxToken": "vrcx-scenario-api-token", "Content-Type": "application/json"})
            response = conn.getresponse()
            self.assertEqual(response.status, 200 if body else 204)
            return json.load(response) if body else None
        finally:
            conn.close()

    async def test_scoped_reads_then_revocation(self):
        token = self.manage("POST", body={"name": "Assistant test", "expiresInDays": 1})
        try:
            client = Client(token["secret"], port=5399)
            infer = AsyncMock(side_effect=[{"transcript": "Who is online?"},
                                           {"reads": [{"source": "online", "name": "", "window": "default"}]},
                                           {"text": "Alice Example is online."}])
            assistant = Assistant(SimpleNamespace(mcp=client, infer=infer))
            online = await client.call("get_voice_context", topic="online", limit=5)
            self.assertIn("Alice Example", json.dumps(online))
            reply = await assistant.turn({}, speak=False, include_heard=True)
            self.assertIn("Alice Example", reply["text"])
            self.assertEqual(reply["heard"], "Who is online?")
            facts = json.dumps(infer.await_args.args[1]["facts"])
            self.assertIn("Alice Example", facts)
            self.assertNotIn("usr_", facts)
            await client.call("get_my_avatars", limit=5)
            controls = await client.call("get_avatar_controls", limit=5)
            self.assertIsInstance(controls["controls"]["items"], list)
            await client.call("get_social_context", kind="activity", timeWindow="7d", limit=1)
        finally:
            self.manage("DELETE", "/" + token["token"]["id"])
        with self.assertRaises(Unavailable):
            await client.call("get_voice_context", topic="online", limit=5)


if __name__ == "__main__":
    unittest.main()
