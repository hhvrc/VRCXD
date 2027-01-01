import json
import unittest
from unittest.mock import AsyncMock, Mock, patch

from vrcxd_voice.assistant import Assistant, Services, parse_turn
from vrcxd_voice.protocol import BadRequest


class AssistantTests(unittest.IsolatedAsyncioTestCase):
    async def test_dialogue_rejects_unknown_worker_decisions(self):
        service = Mock(infer=AsyncMock(return_value={"reads": []}))
        with self.assertRaises(ValueError):
            await Services.dialogue(service, "scene", "Who is here?", 5)
        service.infer.assert_awaited_once_with("dialogue/scene", {"text": "Who is here?", "allowAi": True}, 5)

    async def test_model_can_infer_a_scene_without_a_trigger_and_exit_without_replaying_a_command(self):
        service = Mock(dialogue=AsyncMock(side_effect=["fiction", "unrelated_question", "independent"]),
                       infer=AsyncMock(side_effect=[
                           {"transcript": "The ship is sinking, captain. I am your navigator."},
                           {"text": "To the lifeboats."},
                           {"transcript": "Launch VRChat"}, {"text": "Back to normal."},
                           {"transcript": "What is roleplay?"}, {"reads": []}, {"text": "Acting a part."}]))
        assistant = Assistant(service)
        for _ in range(2):
            self.assertEqual(set(await assistant.turn({}, False, True)), {"text", "pcm"})
        self.assertIsNone(assistant.scene)
        await assistant.turn({}, False, True)
        self.assertNotIn("ship", service.infer.await_args.args[1]["text"])
        self.assertEqual([c.args[0] for c in service.infer.await_args_list].count("route"), 1)

    async def test_short_chat_followup_does_not_become_a_friend_lookup(self):
        service = Mock(dialogue=AsyncMock(side_effect=['independent', 'chat_followup', 'independent']), infer=AsyncMock(side_effect=[
            {"transcript": "What is the capital of France?"}, {"reads": []}, {"text": "Paris."},
            {"transcript": "And Germany?"}, {"text": "Berlin."},
            {"transcript": "And which friends are online?"}, {"reads": [read("online")]}, {"text": "Jamie."}]))
        service.mcp.call = AsyncMock(return_value={"topic": "online", "observedAt": "2026-01-01T14:30:00Z"})
        assistant = Assistant(service)
        await assistant.turn({}, False)
        await assistant.turn({}, False)
        self.assertIn("France", service.infer.await_args.args[1]["text"])
        service.mcp.call.assert_not_awaited()
        await assistant.turn({}, False)
        self.assertEqual(service.infer.await_args_list[-2].args[1]["text"], "And which friends are online?")
        self.assertEqual(service.mcp.call.await_args.kwargs["topic"], "online")

    async def test_new_question_cannot_reuse_the_previous_lobby_answer(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[
            {"transcript": "Who is here?"}, {"reads": [read("people")]}, {"text": "Kai is here."},
            {"transcript": "Which friends are online?"}, {"reads": [read("online")]}, {"text": "Jamie."}]))
        service.mcp.call = AsyncMock(side_effect=[
            {"topic": topic, "observedAt": "2026-01-01T14:30:00+01:00"} for topic in ["people", "online"]])
        assistant = Assistant(service)
        await assistant.turn({}, False)
        self.assertEqual((await assistant.turn({}, False))["text"], "Jamie.")
        for call in service.infer.await_args_list[-2:]:
            self.assertEqual(call.args[1]["text"], "Which friends are online?")
        self.assertEqual(service.mcp.call.await_args.kwargs["topic"], "online")

    async def test_scene_turns_have_no_account_reads_commands_or_shortcut_transcripts(self):
        service = Mock(dialogue=AsyncMock(side_effect=['fiction', 'fiction', 'fiction', 'leave_scene']), infer=AsyncMock(side_effect=[
            {"transcript": "Start role play as a pilot"}, {"text": "Welcome aboard."},
            {"transcript": "Who is here?"}, {"text": "The captain."},
            {"transcript": "Close VRChat"}, {"text": "We are landing."},
            {"transcript": "Drop the act."}, {"text": "Back to normal."},
            {"transcript": "Launch VRChat in desktop mode."}]))
        service.mcp.call = AsyncMock()
        assistant = Assistant(service)
        for _ in range(4):
            result = await assistant.turn({}, False, True, True)
            self.assertEqual(set(result), {"text", "pcm"})
        calls = [call.args[1] for call in service.infer.await_args_list if call.args[0] == "answer"]
        self.assertEqual(len(calls), 4)
        self.assertEqual(calls[0]["text"].count("Assistant:"), 1)
        self.assertTrue(calls[1]["text"].endswith(
            "User: Start role play as a pilot\nAssistant: Welcome aboard.\nUser: Who is here?\nAssistant:"))
        self.assertNotIn("Welcome aboard.", calls[2]["text"])
        self.assertIn("pilot", calls[2]["text"])
        service.mcp.call.assert_not_awaited()
        self.assertEqual(await assistant.turn({}, False), {"transcript": "Launch VRChat in desktop mode."})

    async def test_fiction_expires_and_never_supplies_account_context(self):
        service = Mock(dialogue=AsyncMock(side_effect=['fiction', 'independent']), infer=AsyncMock(side_effect=[
            {"transcript": "Can we RP?"}, {"text": "Hello captain."},
            {"transcript": "What about yesterday?"}, {"reads": []}, {"text": "Unknown."}]))
        assistant = Assistant(service)
        await assistant.turn({}, False)
        assistant.scene = (*assistant.scene[:2], assistant.scene[2] - 61)
        await assistant.turn({}, False)
        self.assertEqual(service.infer.await_args_list[-2].args[0], "route")
        self.assertEqual(service.infer.await_args.args[1]["text"], "What about yesterday?")

    async def test_help_uses_the_generated_reply_without_accessing_account_data(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[
            {"transcript": "What can you help me with?"}, {"reads": []},
            {"text": "I can explain VRChat."}]))
        service.mcp.call = AsyncMock()
        result = await Assistant(service).turn({}, False)
        service.mcp.call.assert_not_awaited()
        self.assertEqual(service.infer.await_args.args[1]["facts"], [])
        self.assertEqual(result["text"], "I can explain VRChat.")

    def test_local_worker_and_api_port(self):
        env = {"VOICE_TOKEN": "a" * 48, "ASSISTANT_MCP_TOKEN": "vrcxd_mcp_" + "b" * 40,
               "ASSISTANT_SHARE_CONTEXT": "1", "ASSISTANT_MCP_PORT": "6000",
               "ASSISTANT_WORKER_TOKEN": "c" * 48, "ASSISTANT_WORKER": "http://127.0.0.1:8090"}
        with patch.dict("os.environ", env, clear=True):
            services = Services()
            self.assertTrue(services.loopback)
            self.assertEqual(services.mcp._port, 6000)
            self.assertNotEqual(services.worker_token, services.token)
        for url in ["http://worker", "http://127.0.0.1@remote", "https://worker/path"]:
            with patch.dict("os.environ", env | {"ASSISTANT_WORKER": url}, clear=True):
                with self.assertRaises(ValueError):
                    Services()

    async def test_planner_cannot_introduce_an_unmentioned_friend(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[{"transcript": "Who is online?"},
                                                   {"reads": [read("locate", "Imaginary")]}]))
        service.mcp.call = AsyncMock()
        await Assistant(service).turn({}, False)
        service.mcp.call.assert_not_awaited()

    async def test_live_avatar_replaces_stale_profile_and_stays_out_of_recognition(self):
        avatar = {"name": "Cloud", "toggleLabels": ["jacket"], "switchEnabled": True}
        body = {"allowAi": True, "audio": "AAA=", "language": "auto", "speak": False, "liveAvatar": avatar}
        clip, _, _ = parse_turn(json.dumps(body).encode())
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[
            {"transcript": "What am I wearing?"}, {"reads": [{"source": "avatars", "name": "", "window": "default"}]},
            {"text": "Cloud"}]))
        service.mcp.call = AsyncMock(return_value={"current": {"name": "Old"}, "avatars": {"items": [{"isCurrent": True}]}})
        await Assistant(service).turn(clip, False)
        calls = service.infer.await_args_list
        self.assertNotIn("liveAvatar", calls[0].args[1])
        facts = calls[-1].args[1]["facts"]
        self.assertEqual(facts[-1], {"liveAvatar": avatar})
        self.assertNotIn("Old", str(facts))
        self.assertNotIn("isCurrent", str(facts))
        for bad in [{"continuation": 1}, {"liveAvatar": avatar | {"token": "x"}}, {"liveAvatar": avatar | {"toggleLabels": ["x"] * 49}}]:
            with self.assertRaises(BadRequest):
                parse_turn(json.dumps(body | bad).encode())

    async def test_stop_ends_followup_without_calling_model(self):
        service = Mock(infer=AsyncMock(return_value={"transcript": "Stop listening."}))
        self.assertEqual(await Assistant(service).turn({"continuation": True}, False), {"transcript": None})
        service.dialogue.assert_not_called()

    def test_no_account_or_tool_overrides(self):
        body = {"allowAi": True, "audio": "AAA=", "language": "auto", "speak": True}
        self.assertTrue(parse_turn(json.dumps(body).encode())[1])
        for extra in [{"account": "other"}, {"tool": "set_memo"}, {"allowAi": 1}, {"speak": 1}, {"includeHeard": 1}]:
            with self.assertRaises(BadRequest):
                parse_turn(json.dumps(body | extra).encode())

    async def test_command_has_only_the_actual_transcript(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(return_value={"transcript": "Wear Amber."}))
        self.assertEqual(await Assistant(service).turn({}, True), {"transcript": "Wear Amber."})
        self.assertEqual(service.infer.await_args.args[:2], ("rehearse", {}))

    async def test_controls_never_wait_for_the_model(self):
        for phrase in ("Start VRChat in desktop mode", "Toggle my shirt", "Draft chatbox hello", "Set eye height to 150 centimeters",
                       "Take a photo", "Shortcut red", "Open an invite plus to my home world",
                       "Type Hello in my text box please.", "Write hello into the chatbox",
                       "Turn the jacket off", "Toggled jacket", "Glow to 50%", "Set glow to 35 percent"):
            service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(return_value={"transcript": phrase}))
            self.assertEqual(await Assistant(service).turn({}, True), {"transcript": phrase})
            service.infer.assert_awaited_once()
            service.dialogue.assert_not_awaited()

    async def test_chat_cannot_report_an_unexecuted_game_action(self):
        for answer in ("Sure, I'll type hello in your text box.", "You toggled the jacket.", "I changed your avatar."):
            service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[
                {"transcript":"Did that work?"}, {"reads":[]}, {"text":answer}]))
            result = await Assistant(service).turn({}, False)
            self.assertIn("didn't run", result["text"])

    async def test_no_promise_to_schedule_a_future_alert(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(return_value={"transcript": "Tell me when Sam comes online"}))
        result = await Assistant(service).turn({}, False)
        self.assertIn("No alert was set", result["text"])
        service.infer.assert_awaited_once()

    async def test_model_selects_reads_and_writes_the_answer_from_minimal_facts(self):
        service = Mock(dialogue=AsyncMock(side_effect=['independent', 'contextual_lookup']), infer=AsyncMock(side_effect=[
            {"transcript": "Compare my visit with my game."},
            {"reads": [read("current"), read("current")]},
            {"text": "The game started earlier."}, b"abc0",
            {"transcript": "What about yesterday?"}, {"reads": [read("activity", window="yesterday")]},
            {"text": "Yesterday was shorter."}]))
        now = "2026-01-01T14:30:00+01:00"
        service.mcp.call = AsyncMock(side_effect=[
            {"topic": "session", "observedAt": now, "gameStartedAt": "2026-01-01T11:30:00Z"},
            {"account": {"id": "usr_private"}, "topic": "world", "observedAt": now, "room": {
                "source": "game_log", "joinedAt": "2026-01-01T13:22:00Z", "memo": "secret"}},
            {"result": {"totals": {"playtimeMs": 600000}}}])
        assistant = Assistant(service)
        result = await assistant.turn({}, True, True)
        self.assertEqual(result["text"], "The game started earlier.")
        self.assertIn("Compare", result["heard"])
        self.assertTrue(result["pcm"])
        facts = service.infer.await_args_list[2].args[1]["facts"]
        self.assertEqual(facts[0]["timeInCurrentLobby"], "0h 8m")
        self.assertEqual(facts[0]["timeOnlineAcrossAllLobbies"], "2h 0m")
        self.assertNotIn("secret", str(facts))
        self.assertNotIn("usr_", str(facts))
        await assistant.turn({}, False)
        self.assertIn("The game started earlier.", service.infer.await_args_list[5].args[1]["text"])
        self.assertEqual(service.mcp.call.await_args.kwargs["timeWindow"], "yesterday")

    async def test_ambiguous_names_only_pass_choices_and_never_locations(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[
            {"transcript": "Where is Pax?"}, {"reads": [read("locate", "Pax")]}, {"text": "Which Pax?"}]))
        service.mcp.call = AsyncMock(return_value={"topic": "locate", "observedAt": "2026-02-02T10:30:00Z",
            "friends": {"total": 2, "items": [{"displayName": "Pax1", "worldName": "secret"},
                                               {"displayName": "Pax2", "userId": "usr_hidden"}]}})
        await Assistant(service).turn({}, False)
        facts = service.infer.await_args.args[1]["facts"]
        self.assertEqual(facts[0]["data"], {"askWhichFriend": ["Pax1", "Pax2"]})

    async def test_bad_plans_cannot_call_arbitrary_tools_or_override_the_account(self):
        for reads in [[read("set_memo")], [read("online") | {"account": "usr_other"}],
                      [read("current")] * 3, [read("locate", "usr_hidden")]]:
            service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[{"transcript": "Hello"}, {"reads": reads}]))
            service.mcp.call = AsyncMock()
            result = await Assistant(service).turn({}, False)
            self.assertIn("couldn't verify", result["text"])
            service.mcp.call.assert_not_awaited()

    async def test_lookup_failure_never_falls_back_to_guessing(self):
        service = Mock(dialogue=AsyncMock(return_value="independent"), infer=AsyncMock(side_effect=[{"transcript": "Where am I?"}, {"reads": [read("current")]}]))
        service.mcp.call = AsyncMock(side_effect=OSError())
        result = await Assistant(service).turn({}, False)
        self.assertIn("couldn't verify", result["text"])
        self.assertEqual(service.infer.await_count, 2)


def read(source, name="", window="default"):
    return {"source": source, "name": name, "window": window}
