import json
import unittest
from unittest.mock import Mock

from vrcxd_voice.mcp import Client, Unavailable, VERSION, result


class McpTests(unittest.IsolatedAsyncioTestCase):
    async def test_initializes_once_and_never_forwards_an_account_or_other_tool(self):
        client = Client("vrcxd_mcp_test")
        client._send = Mock(side_effect=[
            json.dumps({"jsonrpc": "2.0", "id": 1, "result": {
                "protocolVersion": VERSION, "capabilities": {"tools": {}}}}).encode(), b"",
            b'event: message\ndata: {"jsonrpc":"2.0","id":2,"result":{"structuredContent":{"n":2}}}\n\n',
            b'{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"{}"}]}}',
        ])
        self.assertEqual(await client.call("get_voice_context", view="online"), {"n": 2})
        self.assertEqual(await client.call("get_my_avatars"), {})
        with self.assertRaises(ValueError):
            await client.call("get_voice_context", account="other")
        with self.assertRaises(ValueError):
            await client.call("set_world_memo")
        self.assertEqual([c.args[0]["method"] for c in client._send.call_args_list],
                         ["initialize", "notifications/initialized", "tools/call", "tools/call"])

    def test_accepts_split_events_and_skips_notifications(self):
        raw = (b': keepalive\r\n\r\ndata: {"jsonrpc":"2.0","method":"notifications/progress"}\n\n'
               b'event: message\ndata: {"jsonrpc":"2.0","id":1,\ndata: "result":{"ok":true}}\n\n')
        self.assertEqual(result(raw, 1), {"ok": True})

    def test_errors_and_mismatched_ids_do_not_become_answers(self):
        for raw in (b'{"jsonrpc":"2.0","id":1,"result":{"isError":true}}',
                    b'{"jsonrpc":"2.0","id":1,"error":{}}',
                    b'{"jsonrpc":"2.0","id":2,"result":{}}',
                    b'{"jsonrpc":"2.0","id":true,"result":{}}'):
            with self.assertRaises(Unavailable):
                result(raw, 1)
        with self.assertRaises(ValueError):
            Client("ordinary-api-token")
