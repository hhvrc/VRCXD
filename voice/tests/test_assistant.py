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

    async def test_room_session_and_follow_up_use_distinct_clocks_without_a_model(self):
        service = Mock(infer=AsyncMock(side_effect=[{"transcript": t} for t in (
            "How long have I been in the current lobby?", "And overall?", "How long have I been online?",
            "What about this room?", "How long have I been here?", "How long have I been playing?")]))
        now = "2026-01-01T14:30:00+01:00"
        room = {"topic": "world", "observedAt": now, "room": {"source": "game_log", "joinedAt": "2026-01-01T13:22:00Z"}}
        game = {"topic": "session", "observedAt": now, "gameStartedAt": "2026-01-01T11:30:00Z"}
        service.mcp.call = AsyncMock(side_effect=[room, game, game, room, {"topic": "world"},
                                                 dict(game, gameStartedAt="2026-01-01T16:00:00Z")])
        assistant = Assistant(service)
        for expected in ("8 minutes", "2 hours", "2 hours", "8 minutes", "can't verify", "can't verify"):
            self.assertIn(expected, (await assistant.turn({}, False))["text"])
        self.assertEqual([c.kwargs["topic"] for c in service.mcp.call.await_args_list],
                         ["world", "session", "session", "world", "world", "session"])

    async def test_what_is_a_friend_up_to_passes_just_the_spoken_name(self):
        for clip, name in [("What's Pax up to?", "pax"), ("What is Rin doing right now?", "rin")]:
            service = Mock(infer=AsyncMock(return_value={"transcript": clip}))
            service.mcp.call = AsyncMock(return_value={"topic": "locate", "friends": {
                "total": 1, "items": [{"displayName": "Rin22", "whereabouts": "private"}]}})
            self.assertIn("private", (await Assistant(service).turn({}, False))["text"])
            service.mcp.call.assert_awaited_once_with("get_voice_context", topic="locate", limit=5, name=name)
            service.infer.assert_awaited_once()

    async def test_here_means_the_current_vrchat_instance(self):
        service = Mock(infer=AsyncMock(side_effect=[{"transcript": q} for q in (
            "Who made this world?", "Is this public?", "How many people are here?", "Which friends are here?")]))
        async def query(tool, topic, limit):
            return {"topic": topic, "room": {"source": "game_log", "worldAuthor": "Creator", "instanceType": "Public"},
                    "counts": {"friends": 2}, "people": {"total": 20, "items": [
                        {"isFriend": True, "displayName": "Pax"}, {"isFriend": True, "displayName": "Rin"}]}}
        service.mcp.call = query
        assistant = Assistant(service)
        for expected in ("Creator", "Public", "21 players", "Pax"):
            self.assertIn(expected, (await assistant.turn({}, False))["text"])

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
        reply_prompt = service.infer.await_args_list[-1].args[1]["text"]
        self.assertIn("Previous VRChat topic: locate", reply_prompt)
        self.assertNotIn("Alex", reply_prompt)
        self.assertNotIn("private", reply_prompt)
