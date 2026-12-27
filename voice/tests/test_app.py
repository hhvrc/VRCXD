import asyncio
import base64
import logging
import unittest
from unittest import mock

import httpx

from vrcxd_voice import app as app_module
from vrcxd_voice.app import create_app
from vrcxd_voice.config import load
from vrcxd_voice.openai_api import ServiceUnavailable
from vrcxd_voice.protocol import MAX_BODY_BYTES

TOKEN = "correct-token-correct-token-correct"
AUTH = {"Authorization": f"Bearer {TOKEN}"}
AUDIO = base64.b64encode(b"\1\0" * 1600).decode()
CHOICES = [{"id": 0, "phrase": "mute"}, {"id": 9, "phrase": "open friend list"}]


class FakeSpeech:
    def __init__(self, said=None, error=None):
        self.said, self.error, self.calls = said, error, []
        self.gate = asyncio.Event()
        self.gate.set()
        self.running = self.most_running = 0

    async def transcribe(self, audio, language):
        self.calls.append((audio, language))
        self.running += 1
        self.most_running = max(self.most_running, self.running)
        try:
            await self.gate.wait()
            if self.error:
                raise self.error
            return self.said
        finally:
            self.running -= 1

    async def close(self):
        pass


class FakeChooser:
    def __init__(self, id=None, error=None):
        self.id, self.error, self.calls = id, error, []

    async def choose(self, transcript, choices):
        self.calls.append(transcript)
        if self.error:
            raise self.error
        return self.id

    async def close(self):
        pass


class AppTests(unittest.IsolatedAsyncioTestCase):
    def client(self, speech, chooser=None, **env):
        config = load({"VOICE_TOKEN": TOKEN, **env})
        client = httpx.AsyncClient(
            transport=httpx.ASGITransport(create_app(config, speech, chooser)), base_url="http://worker"
        )
        self.addAsyncCleanup(client.aclose)
        return client

    async def send(self, client, **changes):
        body = {"audio": AUDIO, "choices": CHOICES, "language": "auto"} | changes
        return await client.post("/v1/command", json=body, headers=AUTH)

    async def test_coordinator_cannot_choose_game_commands(self):
        secret = "z" * 48
        chooser = FakeChooser()
        chooser.answer = mock.AsyncMock(return_value="A short answer.")
        client = self.client(FakeSpeech(), chooser, VOICE_COORDINATOR_TOKEN=secret)
        headers = {"Authorization": "Bearer " + secret}
        data = {"text": "Any ideas?", "allowAi": True}
        self.assertEqual((await client.post("/v1/answer", json=data, headers=headers)).status_code, 200)
        self.assertEqual((await client.post("/v1/command", json={}, headers=headers)).status_code, 401)

    async def test_conversation_requires_auth_and_consent_and_returns_only_text(self):
        chooser = FakeChooser()
        chooser.answer = mock.AsyncMock(return_value="Try a puzzle.")
        client = self.client(FakeSpeech(), chooser)
        data = {"text": "Any ideas?", "allowAi": True}
        self.assertEqual((await client.post("/v1/answer", json=data)).status_code, 401)
        for change in [{"allowAi": False}, {"allowAi": 1}, {"text": " "}, {"text": "a" * 1025}, {"id": 1}]:
            self.assertEqual((await client.post("/v1/answer", json=data | change, headers=AUTH)).status_code, 400)
        result = await client.post("/v1/answer", json=data, headers=AUTH)
        self.assertEqual(result.json(), {"text": "Try a puzzle."})
        chooser.answer.assert_awaited_once_with("Any ideas?", grounded=False)
        self.assertEqual(chooser.calls, [])

    async def test_only_supplied_facts_select_the_account_prompt(self):
        chooser = FakeChooser()
        chooser.answer = mock.AsyncMock(return_value="Hello.")
        client = self.client(FakeSpeech(), chooser)
        for facts in ([], [{"worldName": "Amber Bay"}]):
            data = {"text": "Where are we?", "allowAi": True, "facts": facts}
            result = await client.post("/v1/answer", json=data, headers=AUTH)
            self.assertEqual(result.status_code, 200)
            self.assertEqual(chooser.answer.await_args.kwargs["grounded"], bool(facts))

    async def test_dialogue_uses_the_authenticated_router_and_a_known_state(self):
        chooser = FakeChooser()
        chooser.dialogue = mock.AsyncMock(return_value={"intent": "fiction"})
        client = self.client(FakeSpeech(), chooser)
        data = {"allowAi": True, "text": "The storm is coming, captain!"}
        header = {"VRCXD-Dialogue": "scene"}
        self.assertEqual((await client.post("/v1/route", json=data, headers=header)).status_code, 401)
        bad = {**AUTH, "VRCXD-Dialogue": "command"}
        self.assertEqual((await client.post("/v1/route", json=data, headers=bad)).status_code, 400)
        reply = await client.post("/v1/route", json=data, headers={**AUTH, **header})
        self.assertEqual(reply.json(), {"intent": "fiction"})
        chooser.dialogue.assert_awaited_once_with(data["text"], "scene")

    async def test_a_spoken_command_answers_with_its_id_only(self):
        speech = FakeSpeech("Mute.")
        response = await self.send(self.client(speech), language="nb")
        self.assertEqual((response.status_code, response.content), (200, b'{"id":0}'))
        self.assertEqual(speech.calls, [(b"\1\0" * 1600, "no")])

    async def test_not_understood_and_unknown_are_null(self):
        for said in (None, "", "something else"):
            with self.subTest(said):
                response = await self.send(self.client(FakeSpeech(said)))
                self.assertEqual((response.status_code, response.content), (200, b'{"id":null}'))

    async def test_the_model_is_never_asked_without_allow_ai(self):
        chooser = FakeChooser(9)
        client = self.client(FakeSpeech("show me my friends"), chooser)
        for changes in ({}, {"allowAi": False}):
            self.assertEqual((await self.send(client, **changes)).json(), {"id": None})
        for wrong in ("true", 1, None):
            self.assertEqual((await self.send(client, allowAi=wrong)).status_code, 400)
        self.assertEqual(chooser.calls, [])

        self.assertEqual((await self.send(client, allowAi=True)).json(), {"id": 9})
        self.assertEqual(chooser.calls, ["show me my friends"])

    async def test_the_model_is_not_asked_when_the_matcher_can_tell(self):
        chooser = FakeChooser(9)
        self.assertEqual((await self.send(self.client(FakeSpeech("mute"), chooser), allowAi=True)).json(), {"id": 0})
        same = [{"id": 1, "phrase": "go"}, {"id": 2, "phrase": "Go!"}]
        client = self.client(FakeSpeech("go"), chooser)
        self.assertEqual((await self.send(client, allowAi=True, choices=same)).json(), {"id": None})
        self.assertEqual(chooser.calls, [])

    async def test_allow_ai_without_a_model_is_only_the_matcher(self):
        response = await self.send(self.client(FakeSpeech("show me my friends")), allowAi=True)
        self.assertEqual(response.json(), {"id": None})

    async def test_no_choices_need_no_recognition(self):
        speech = FakeSpeech("mute")
        self.assertEqual((await self.send(self.client(speech), choices=[])).json(), {"id": None})
        self.assertEqual(speech.calls, [])

    async def test_a_wrong_token_is_refused_before_the_body_is_read(self):
        speech = FakeSpeech("mute")
        client = self.client(speech)
        read = []

        async def body():
            read.append(True)
            yield b""

        for header in (None, "", TOKEN, f"Basic {TOKEN}", "Bearer", "Bearer wrong", f"Bearer {TOKEN}x", "Bearer \xe5"):
            with self.subTest(header):
                headers = {} if header is None else {"Authorization": header.encode("latin-1")}
                for path in ("/v1/command", "/v1/rehearse"):
                    response = await client.post(path, content=body(), headers=headers)
                    self.assertEqual(response.status_code, 401)
        self.assertEqual((read, speech.calls), ([], []))

    async def test_bad_and_oversized_bodies(self):
        client = self.client(FakeSpeech("mute"))
        self.assertEqual((await client.post("/v1/command", content=b"{", headers=AUTH)).status_code, 400)

        sent = 0

        async def endless():
            nonlocal sent
            while True:
                sent += 100_000
                yield b"x" * 100_000

        self.assertEqual((await client.post("/v1/command", content=endless(), headers=AUTH)).status_code, 413)
        self.assertLessEqual(sent, MAX_BODY_BYTES + 200_000)

    async def test_work_and_queue_are_bounded(self):
        speech = FakeSpeech("mute")
        speech.gate.clear()
        client = self.client(speech, VOICE_CONCURRENCY="1", VOICE_QUEUE="1")
        admitted = [asyncio.create_task(self.send(client)) for _ in range(2)]
        await asyncio.sleep(0.05)
        refused = await self.send(client)
        self.assertEqual((refused.status_code, refused.headers["retry-after"]), (429, "1"))

        speech.gate.set()
        self.assertEqual([(await task).json() for task in admitted], [{"id": 0}, {"id": 0}])
        self.assertEqual(speech.most_running, 1)
        # Its place is free again.
        self.assertEqual((await self.send(client)).status_code, 200)

    async def test_a_stuck_recognition_times_out_and_frees_its_place(self):
        speech = FakeSpeech("mute")
        speech.gate.clear()
        client = self.client(speech, VOICE_TIMEOUT_SECONDS="1", VOICE_QUEUE="0")
        self.assertEqual((await self.send(client)).status_code, 503)
        speech.gate.set()
        self.assertEqual((await self.send(client)).status_code, 200)

    async def test_a_stalled_body_times_out(self):
        async def stalled():
            yield b"{"
            await asyncio.sleep(60)

        with mock.patch.object(app_module, "BODY_SECONDS", 0.05):
            response = await self.client(FakeSpeech()).post("/v1/command", content=stalled(), headers=AUTH)
        self.assertEqual(response.status_code, 408)

    async def test_failures_are_not_reported_as_not_understood(self):
        self.assertEqual((await self.send(self.client(FakeSpeech(error=RuntimeError("cuda"))))).status_code, 500)
        self.assertEqual((await self.send(self.client(FakeSpeech(error=ServiceUnavailable("x"))))).status_code, 503)
        client = self.client(FakeSpeech("show me my friends"), FakeChooser(error=ServiceUnavailable("x")))
        self.assertEqual((await self.send(client, allowAi=True)).status_code, 503)

    async def test_nothing_said_offered_or_secret_is_logged(self):
        with self.assertLogs(level=logging.DEBUG) as logs:
            await self.send(self.client(FakeSpeech("mute")))
            await self.send(self.client(FakeSpeech("private words"), FakeChooser(9)), allowAi=True)
            failed = await self.send(self.client(FakeSpeech(error=RuntimeError("private words"))))
        written = "\n".join(logs.output)
        self.assertIn("step=matcher", written)
        self.assertIn("step=model", written)
        for secret in ("private", "mute", "friend", TOKEN, AUDIO[:40]):
            self.assertNotIn(secret, written)
        self.assertNotIn("private", failed.text)

    async def rehearse(self, client, **changes):
        body = {"audio": AUDIO, "language": "auto"} | changes
        return await client.post("/v1/rehearse", json=body, headers=AUTH)

    async def test_a_rehearsal_answers_with_what_was_heard_and_never_asks_the_model(self):
        chooser = FakeChooser(9)
        speech = FakeSpeech("Bær Ember.")
        response = await self.rehearse(self.client(speech, chooser), language="nb")
        self.assertEqual((response.status_code, response.json()), (200, {"transcript": "Bær Ember."}))
        self.assertEqual(speech.calls, [(b"\1\0" * 1600, "no")])
        for said in (None, ""):
            response = await self.rehearse(self.client(FakeSpeech(said), chooser))
            self.assertEqual((response.status_code, response.content), (200, b'{"transcript":null}'))
        self.assertEqual(chooser.calls, [])

    async def test_a_rehearsal_takes_no_command_and_a_command_gives_no_transcript(self):
        speech = FakeSpeech("mute")
        client = self.client(speech)
        for changes in ({"choices": CHOICES}, {"allowAi": True}, {"audio": "*"}, {"language": "xx"}):
            with self.subTest(changes):
                self.assertEqual((await self.rehearse(client, **changes)).status_code, 400)
        self.assertEqual((await client.get("/v1/rehearse", headers=AUTH)).status_code, 405)
        self.assertEqual(speech.calls, [])
        self.assertEqual((await self.send(client)).json(), {"id": 0})

    async def test_an_oversized_rehearsal_is_refused(self):
        response = await self.client(FakeSpeech()).post(
            "/v1/rehearse", content=b"x" * (MAX_BODY_BYTES + 1), headers=AUTH
        )
        self.assertEqual(response.status_code, 413)

    async def test_rehearsals_and_commands_share_the_same_places(self):
        speech = FakeSpeech("mute")
        speech.gate.clear()
        client = self.client(speech, VOICE_CONCURRENCY="1", VOICE_QUEUE="1")
        admitted = [asyncio.create_task(send(client)) for send in (self.send, self.rehearse)]
        await asyncio.sleep(0.05)
        for send in (self.send, self.rehearse):
            self.assertEqual((await send(client)).status_code, 429)
        speech.gate.set()
        self.assertEqual([(await task).json() for task in admitted], [{"id": 0}, {"transcript": "mute"}])
        self.assertEqual(speech.most_running, 1)

    async def test_a_stuck_or_failed_rehearsal_frees_its_place(self):
        speech = FakeSpeech("mute")
        speech.gate.clear()
        client = self.client(speech, VOICE_TIMEOUT_SECONDS="1", VOICE_QUEUE="0")
        self.assertEqual((await self.rehearse(client)).status_code, 503)
        speech.gate.set()
        speech.error = ServiceUnavailable("x")
        self.assertEqual((await self.rehearse(client)).status_code, 503)
        speech.error = None
        self.assertEqual((await self.rehearse(client)).status_code, 200)

    async def test_nothing_of_a_rehearsal_is_logged(self):
        with self.assertLogs(level=logging.DEBUG) as logs:
            await self.rehearse(self.client(FakeSpeech("private words")))
            failed = await self.rehearse(self.client(FakeSpeech(error=RuntimeError("private words"))))
        written = "\n".join(logs.output)
        self.assertIn("rehearse status=200", written)
        self.assertIn("rehearse failed with RuntimeError", written)
        for secret in ("private", TOKEN, AUDIO[:40]):
            self.assertNotIn(secret, written)
        self.assertEqual((failed.status_code, failed.json()), (500, {"error": "internal error"}))

    async def test_ready_needs_no_token_and_tells_nothing_else(self):
        response = await self.client(FakeSpeech()).get("/ready")
        self.assertEqual((response.status_code, response.json()), (200, {"ready": True}))
