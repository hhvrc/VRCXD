import json
import unittest
from unittest.mock import AsyncMock, Mock

from vrcxd_voice.assistant import Assistant, parse_turn
from vrcxd_voice.protocol import BadRequest


class AssistantTests(unittest.IsolatedAsyncioTestCase):
    def test_no_account_or_tool_overrides(self):
        body = {"allowAi": True, "audio": "AAA=", "language": "auto", "speak": True}
        self.assertTrue(parse_turn(json.dumps(body).encode())[1])
        for extra in [{"account": "other"}, {"tool": "set_memo"}, {"allowAi": 1}, {"speak": 1}, {"includeHeard": 1}]:
            with self.assertRaises(BadRequest):
                parse_turn(json.dumps(body | extra).encode())

    async def test_command_has_only_the_actual_transcript(self):
        service = Mock(infer=AsyncMock(return_value={"transcript": "Wear Amber."}))
        self.assertEqual(await Assistant(service).turn({}, True), {"transcript": "Wear Amber."})
        self.assertEqual(service.infer.await_args.args[:2], ("rehearse", {}))

    async def test_a_missing_language_model_is_not_a_speech_failure(self):
        service = Mock(infer=AsyncMock(side_effect=[
            {"transcript": "Why?"}, {"intent": "chat", "name": ""}, OSError()]))
        result = await Assistant(service).turn({}, False)
        self.assertIn("language model", result["text"])

    async def test_greeting_and_followup_read_the_right_person_without_a_model(self):
        clip = "Hey, who's online?"
        service = Mock(infer=AsyncMock(side_effect=[
            {"transcript": clip}, b"\1\0", {"transcript": "When did I last see the second one?"}]))
        service.mcp.call = AsyncMock(side_effect=[
            {"topic": "online", "friends": {"items": [{"displayName": "Alex"}, {"displayName": "Sam"}], "total": 2}},
            {"result": {"rows": []}},
        ])
        assistant = Assistant(service)
        result = await assistant.turn({}, True, True)
        self.assertEqual(result["heard"], clip)
        self.assertEqual(result["pcm"], "AQA=")
        self.assertIn("Alex and Sam", result["text"])
        result = await assistant.turn({}, False)
        self.assertNotIn("heard", result)
        self.assertIn("Sam", result["text"])
        self.assertEqual(service.mcp.call.await_args.args, ("get_social_context",))
        self.assertEqual(service.mcp.call.await_args.kwargs["user"], "Sam")
        self.assertEqual([c.args[0] for c in service.infer.await_args_list], ["rehearse", "speak", "rehearse"])

    async def test_lookup_failure_never_falls_back_to_guessing(self):
        service = Mock(infer=AsyncMock(return_value={"transcript": "Who is online?"}))
        service.mcp.call = AsyncMock(side_effect=OSError())
        result = await Assistant(service).turn({}, False)
        self.assertIn("couldn't verify", result["text"])
        service.infer.assert_awaited_once()

    async def test_no_promise_to_schedule_a_future_alert(self):
        service = Mock(infer=AsyncMock(return_value={"transcript": "Tell me when Sam comes online"}))
        result = await Assistant(service).turn({}, False)
        self.assertIn("No alert was set", result["text"])
        service.infer.assert_awaited_once()

    async def test_route_knows_only_the_previous_intent(self):
        service = Mock(infer=AsyncMock(side_effect=[
            {"transcript": "Where is Alex?"}, {"transcript": "Any interesting news?"},
            {"intent": "chat", "name": ""}, {"text": "Hello."}]))
        service.mcp.call = AsyncMock(return_value={"topic": "locate", "friends": {
            "items": [{"displayName": "Alex", "whereabouts": "private"}], "total": 1}})
        assistant = Assistant(service)
        await assistant.turn({}, False)
        await assistant.turn({}, False)
        prompt = service.infer.await_args_list[-2].args[1]["text"]
        self.assertIn("locate", prompt)
        self.assertNotIn("Alex", prompt)
