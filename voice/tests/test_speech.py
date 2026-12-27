import io
import os
import unittest
import wave
from types import SimpleNamespace

import httpx
import numpy as np

from vrcxd_voice.config import Endpoint
from vrcxd_voice.openai_api import ServiceUnavailable
from vrcxd_voice.speech import RemoteSpeech, WhisperSpeech, join_segments, to_samples, to_wav

AUDIO = np.array([0, 16384, -32768, 32767], dtype="<i2").tobytes()


def segment(text=" Mute.", avg_logprob=-0.2, compression_ratio=0.8, no_speech_prob=0.01, tokens=()):
    return SimpleNamespace(
        tokens=tokens, text=text, avg_logprob=avg_logprob, compression_ratio=compression_ratio, no_speech_prob=no_speech_prob
    )


class FakeModel:
    def __init__(self, probabilities=(("en", 0.9),), segments=(segment(),)):
        self.probabilities, self.segments = list(probabilities), segments
        self.detected, self.calls = 0, []

    def detect_language(self, samples):
        self.detected += 1
        return self.probabilities[0][0], self.probabilities[0][1], self.probabilities

    def transcribe(self, samples, **options):
        self.calls.append(options)
        return iter(self.segments), None


class TelemetryTests(unittest.TestCase):
    def test_the_libraries_do_not_phone_home(self):
        # Set by importing the package, before anything can import the libraries.
        self.assertEqual(os.environ["ORT_DISABLE_TELEMETRY"], "1")
        self.assertEqual(os.environ["HF_HUB_DISABLE_TELEMETRY"], "1")


class AudioTests(unittest.TestCase):
    def test_samples_are_little_endian_and_scaled(self):
        np.testing.assert_allclose(to_samples(AUDIO), [0, 0.5, -1, 1], atol=1e-4)

    def test_the_wav_holds_the_same_samples(self):
        with wave.open(io.BytesIO(to_wav(to_samples(AUDIO)))) as wav:
            self.assertEqual(wav.getparams()[:3], (1, 2, 16000))
            self.assertEqual(wav.readframes(4), AUDIO)

    def test_segments_whisper_doubts_are_not_understood(self):
        self.assertEqual(join_segments([segment(" Open"), segment(" friends.")]), "Open friends.")
        for doubt in (
            {"avg_logprob": -1.5},
            {"avg_logprob": float("nan")},
            {"compression_ratio": 3.0},
            {"no_speech_prob": 0.9},
        ):
            with self.subTest(doubt):
                self.assertIsNone(join_segments([segment(), segment(**doubt)]))
        self.assertIsNone(join_segments([]))
        self.assertIsNone(join_segments([segment(" ")]))


class WhisperSpeechTests(unittest.IsolatedAsyncioTestCase):
    async def transcribe(self, model, language="auto", languages=("en", "no"), find=lambda samples: samples):
        speech = WhisperSpeech(model, languages, find=find)
        try:
            return await speech.transcribe(AUDIO, language)
        finally:
            await speech.close()

    async def test_auto_decodes_in_the_allowed_language(self):
        model = FakeModel([("da", 0.6), ("en", 0.3), ("no", 0.1)])
        self.assertEqual(await self.transcribe(model), "Mute.")
        self.assertEqual(model.calls[0]["language"], "no")

    async def test_a_given_language_is_not_detected(self):
        model = FakeModel()
        await self.transcribe(model, "de")
        await self.transcribe(model, "auto", ("no",))
        self.assertEqual([call["language"] for call in model.calls], ["de", "no"])
        self.assertEqual(model.detected, 0)

    async def test_speech_in_no_allowed_language_is_not_understood(self):
        model = FakeModel([("ja", 0.95), ("en", 0.02)])
        self.assertIsNone(await self.transcribe(model))
        self.assertEqual(model.calls, [])

    async def test_silence_never_reaches_whisper(self):
        model = FakeModel()
        self.assertIsNone(await self.transcribe(model, find=lambda samples: None))
        self.assertEqual((model.detected, model.calls), (0, []))

    async def test_a_command_at_the_decode_limit_is_never_used(self):
        model = FakeModel(segments=[segment("Mute.", tokens=list(range(95)))])
        self.assertIsNone(await self.transcribe(model, "en"))
        self.assertEqual(model.calls[0]["max_new_tokens"], 96)
        self.assertEqual(model.calls[0]["beam_size"], 1)

    async def test_whisper_gets_no_retries_and_no_hints(self):
        model = FakeModel()
        await self.transcribe(model, "en")
        self.assertEqual(model.calls[0]["temperature"], 0.0)
        self.assertIs(model.calls[0]["condition_on_previous_text"], False)
        self.assertNotIn("initial_prompt", model.calls[0])
        self.assertNotIn("hotwords", model.calls[0])


class RemoteSpeechTests(unittest.IsolatedAsyncioTestCase):
    async def transcribe(self, answer, language="auto", languages=("en", "no"), find=lambda samples: samples):
        self.requests = []

        def handler(request):
            self.requests.append(request)
            return answer

        speech = RemoteSpeech(
            Endpoint("https://ai.example.com/v1", "whisper-1", "key"), languages, find, httpx.MockTransport(handler)
        )
        try:
            return await speech.transcribe(AUDIO, language)
        finally:
            await speech.close()

    async def test_the_recording_is_sent_as_a_wav(self):
        self.assertEqual(await self.transcribe(httpx.Response(200, json={"text": " Mute. "}), "no"), "Mute.")
        request = self.requests[0]
        self.assertEqual(str(request.url), "https://ai.example.com/v1/audio/transcriptions")
        self.assertEqual(request.headers["authorization"], "Bearer key")
        self.assertIn(to_wav(to_samples(AUDIO)), request.content)
        self.assertIn(b'name="language"\r\n\r\nno\r\n', request.content)
        self.assertIn(b'name="model"\r\n\r\nwhisper-1\r\n', request.content)

    async def test_auto_leaves_the_language_to_the_service(self):
        await self.transcribe(httpx.Response(200, json={"text": "x"}))
        self.assertNotIn(b'name="language"', self.requests[0].content)

    async def test_silence_is_not_sent(self):
        self.assertIsNone(await self.transcribe(httpx.Response(500), find=lambda samples: None))
        self.assertEqual(self.requests, [])

    async def test_failures_and_empty_texts(self):
        self.assertIsNone(await self.transcribe(httpx.Response(200, json={"text": ""})))
        for answer in (httpx.Response(401), httpx.Response(200, json={"text": None})):
            with self.assertRaises(ServiceUnavailable):
                await self.transcribe(answer)
