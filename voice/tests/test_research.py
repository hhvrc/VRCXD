import unittest
from concurrent.futures import Future
from unittest.mock import AsyncMock, Mock

from vrcxd_voice.assistant import Assistant, parse_turn
from vrcxd_voice.protocol import BadRequest
from vrcxd_voice.research import Pending, profile


class ResearchTests(unittest.IsolatedAsyncioTestCase):
    def test_poll_is_not_an_audio_turn_or_a_way_to_supply_other_inputs(self):
        token = b'"' + b'a' * 32 + b'"'
        self.assertEqual(parse_turn(b'{"allowAi":true,"poll":' + token + b'}')[0], 'a' * 32)
        for extra in (b'', b',"allowAi":1', b',"allowAi":true,"audio":"AAA="'):
            with self.assertRaises(BadRequest):
                parse_turn(b'{"poll":' + token + extra + b'}')

    async def test_automatic_delivery_and_continuation(self):
        pending = Pending("https://local", "x" * 48, None)
        first, second = Future(), Future()
        pending.pool = Mock()
        pending.pool.submit.side_effect = [first, second]
        service = Mock(dialogue=AsyncMock(side_effect=['extend_research', 'contextual_lookup']), research=pending, auto_research=True, infer=AsyncMock(side_effect=[
            {"transcript": "Ask Hermes about the lobby"}, {"transcript": "Claude, continue"},
            {"transcript": "Who else was there?"}, {"reads": []}, {"text": "Not sure."}]))
        assistant = Assistant(service)
        ack = await assistant.turn({}, False, automatic=True)
        self.assertNotIn("status", ack["text"])
        ticket = ack["ticket"]
        self.assertEqual(assistant.poll(ticket), {"state": "waiting"})
        first.set_result("There are two people.")
        self.assertEqual(assistant.poll("wrong"), {"state": "gone"})
        self.assertEqual(assistant.poll(ticket), {"state": "ready", "text": "There are two people."})
        self.assertEqual(assistant.poll(ticket), {"state": "ready", "text": "There are two people."})
        next_ack = await assistant.turn({}, False, automatic=True)
        self.assertNotEqual(next_ack["ticket"], ticket)
        self.assertEqual(assistant.poll(ticket), {"state": "gone"})
        self.assertIn("There are two people.", pending.pool.submit.call_args.args[1])
        second.set_result("One is a friend.")
        assistant.poll(next_ack["ticket"])
        await assistant.turn({}, False)
        self.assertIn("One is a friend.", service.infer.await_args.args[1]["text"])

    async def test_only_difficult_questions_use_research_and_share_the_recent_exchange(self):
        pending = Pending("https://local", "x" * 48, None)
        pending.pool = Mock()
        pending.pool.submit.return_value = Future()
        service = Mock(dialogue=AsyncMock(side_effect=['independent', 'contextual_lookup', 'independent']), research=pending, auto_research=True, infer=AsyncMock(side_effect=[
            {"transcript": "Who is here?"}, {"reads": []}, {"text": "Amber is here."},
            {"transcript": "Compare their visits with mine."}, {"research": True},
            {"transcript": "What is gravity?"}, {"reads": []}, {"text": "Attraction."}]))
        assistant = Assistant(service)
        await assistant.turn({}, False, automatic=True)
        pending.pool.submit.assert_not_called()
        ack = await assistant.turn({}, False, automatic=True)
        self.assertEqual(ack["ticket"], pending.ticket)
        self.assertIn("Amber is here.", pending.pool.submit.call_args.args[1])
        self.assertIn("Compare their visits with mine.", pending.pool.submit.call_args.args[1])
        self.assertEqual(service.infer.await_args.args[0], "route_research")
        await assistant.turn({}, False, automatic=True)
        self.assertEqual(service.infer.await_args_list[-2].args[0], "route")
        pending.pool.submit.assert_called_once()

    async def test_automatic_research_requires_opt_in_and_delivery_support(self):
        for enabled, delivery in [(False, True), (True, False)]:
            service = Mock(dialogue=AsyncMock(return_value="independent"), auto_research=enabled, infer=AsyncMock(side_effect=[
                {"transcript": "Compare my visits."}, {"research": True}]))
            await Assistant(service).turn({}, False, automatic=delivery)
            self.assertEqual(service.infer.await_args.args[0], "route")
            service.research.handle.assert_not_called()

    def test_private_profile_drops_other_servers_and_extra_tools(self):
        config = profile({"model": {"provider": "custom"}, "hooks": ["other"],
                          "mcp_servers": {"other": {}, "vrcxd": {"url": "https://local/1/mcp",
                          "headers": {}, "command": "unexpected"}}})
        self.assertEqual(list(config["mcp_servers"]), ["vrcxd"])
        self.assertNotIn("hooks", config)
        server = config["mcp_servers"]["vrcxd"]
        self.assertNotIn("command", server)
        self.assertEqual(server["tools"]["include"], ["get_avatar_controls", "get_my_avatars", "get_social_context", "get_voice_context"])

    async def test_explicit_question_stays_off_action_path_and_is_read_only_once(self):
        pending = Pending("https://local", "x" * 48, None)
        job = Future()
        pending.pool = Mock()
        pending.pool.submit.return_value = job
        service = Mock(dialogue=AsyncMock(return_value="independent"), research=pending, infer=AsyncMock(side_effect=[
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
        self.assertEqual(pending.poll(pending.ticket), {"state": "gone"})
        self.assertNotIn("stale", pending.handle("status"))
