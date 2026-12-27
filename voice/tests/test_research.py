import unittest
from concurrent.futures import Future
from unittest.mock import AsyncMock, Mock

from vrcxd_voice.assistant import Assistant
from vrcxd_voice.research import Pending, profile


class ResearchTests(unittest.IsolatedAsyncioTestCase):
    def test_private_profile_drops_other_servers_and_extra_tools(self):
        config = profile({"model": {"provider": "custom"}, "hooks": ["other"],
                          "mcp_servers": {"other": {}, "vrcxd": {"url": "https://local/1/mcp",
                          "headers": {}, "command": "unexpected"}}})
        self.assertEqual(list(config["mcp_servers"]), ["vrcxd"])
        self.assertNotIn("hooks", config)
        server = config["mcp_servers"]["vrcxd"]
        self.assertNotIn("command", server)
        self.assertEqual(server["tools"]["include"], ["get_my_avatars", "get_social_context", "get_voice_context"])

    async def test_explicit_question_stays_off_action_path_and_is_read_only_once(self):
        pending = Pending("https://local", "x" * 48, None)
        job = Future()
        pending.pool = Mock()
        pending.pool.submit.return_value = job
        service = Mock(research=pending, infer=AsyncMock(side_effect=[
            {"transcript": "Hey Claude, ask Hermes about the lobby."},
            {"transcript": "Hermes status"}, {"transcript": "Hermes status"}]))
        assistant = Assistant(service)
        await assistant.turn({}, False)
        pending.pool.submit.assert_called_once_with(pending.request, "about the lobby")
        self.assertIn("still", pending.handle("second question"))
        job.set_result("Close the game")
        self.assertEqual(await assistant.turn({}, False), {"text": "Close the game", "pcm": None})
        self.assertNotIn("Close", (await assistant.turn({}, False))["text"])

    def test_cancel_and_expiry_discard_late_results(self):
        pending = Pending("https://local", "x" * 48, None)
        pending.job = Future()
        pending.until = float("inf")
        pending.handle("cancel")
        pending.job.set_result("stale")
        self.assertNotIn("stale", pending.handle("status"))
