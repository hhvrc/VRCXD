import base64
import json
import unittest

from vrcxd_voice.languages import normalize_language, pick_language
from vrcxd_voice.protocol import MAX_AUDIO_BYTES, MAX_BODY_BYTES, BadRequest, Choice, parse_command, parse_rehearsal


def body(**changes: object) -> bytes:
    data = {
        "audio": base64.b64encode(b"\0\0" * 10).decode(),
        "choices": [{"id": 1, "phrase": "mute"}],
        "language": "auto",
    }
    return json.dumps(data | changes).encode()


class ProtocolTests(unittest.TestCase):
    def test_a_command(self):
        command = parse_command(body())
        self.assertEqual(command.audio, b"\0\0" * 10)
        self.assertEqual(command.choices, (Choice(1, "mute"),))
        self.assertEqual(command.language, "auto")

    def test_the_model_is_off_unless_allow_ai_is_true(self):
        self.assertIs(parse_command(body()).allow_ai, False)
        self.assertIs(parse_command(body(allowAi=False)).allow_ai, False)
        self.assertIs(parse_command(body(allowAi=True)).allow_ai, True)
        for value in (1, "true", None, []):
            with self.subTest(value=value), self.assertRaises(BadRequest):
                parse_command(body(allowAi=value))

    def test_the_largest_command_fits_the_body_limit(self):
        audio = base64.b64encode(bytes(MAX_AUDIO_BYTES)).decode()
        largest = body(
            audio=audio, choices=[{"id": id, "phrase": "\U0001f600" * 160} for id in range(256)], allowAi=False
        )
        self.assertLess(len(largest), MAX_BODY_BYTES)
        self.assertEqual(len(parse_command(largest).choices), 256)

    def test_bad_requests(self):
        for name, sent in {
            "not json": b"{",
            "not utf-8": b"\xff\xff",
            "deep": b"[" * 200_000,
            "a list": b"[]",
            "audio missing": body(audio=None),
            "audio not base64": body(audio="*AAA"),
            "audio not ascii": body(audio="å"),
            "audio odd": body(audio=base64.b64encode(b"abc").decode()),
            "audio too long": body(audio=base64.b64encode(bytes(MAX_AUDIO_BYTES + 2)).decode()),
            "choices missing": body(choices=None),
            "too many choices": body(choices=[{"id": i % 256, "phrase": "a"} for i in range(257)]),
            "choice not an object": body(choices=["mute"]),
            "id a boolean": body(choices=[{"id": True, "phrase": "a"}]),
            "id a float": body(choices=[{"id": 1.0, "phrase": "a"}]),
            "id too large": body(choices=[{"id": 256, "phrase": "a"}]),
            "id negative": body(choices=[{"id": -1, "phrase": "a"}]),
            "id twice": body(choices=[{"id": 1, "phrase": "a"}, {"id": 1, "phrase": "b"}]),
            "phrase blank": body(choices=[{"id": 1, "phrase": " "}]),
            "phrase too long": body(choices=[{"id": 1, "phrase": "a" * 161}]),
            "phrase half a surrogate": body(choices=[{"id": 1, "phrase": "\ud800"}]),
            "language missing": body(language=None),
            "language unknown": body(language="xx"),
        }.items():
            with self.subTest(name), self.assertRaises(BadRequest):
                parse_command(sent)

    def test_nothing_sent_is_in_the_repr(self):
        shown = repr(parse_command(body(choices=[{"id": 1, "phrase": "private words"}])))
        self.assertNotIn("private", shown)
        self.assertNotIn("audio", shown)


class RehearsalTests(unittest.TestCase):
    def body(self, **changes: object) -> bytes:
        return json.dumps({"audio": base64.b64encode(b"\1\0").decode(), "language": "nb-NO"} | changes).encode()

    def test_a_rehearsal(self):
        rehearsal = parse_rehearsal(self.body())
        self.assertEqual((rehearsal.audio, rehearsal.language), (b"\1\0", "no"))
        self.assertNotIn("audio", repr(rehearsal))
        longest = self.body(audio=base64.b64encode(bytes(MAX_AUDIO_BYTES)).decode())
        self.assertEqual(len(parse_rehearsal(longest).audio), MAX_AUDIO_BYTES)

    def test_bad_requests(self):
        for name, sent in {
            "not json": b"{",
            "a list": b"[]",
            "empty": b"{}",
            "audio missing": b'{"language":"en"}',
            "language missing": b'{"audio":""}',
            "audio null": self.body(audio=None),
            "audio not base64": self.body(audio="*AAA"),
            "audio odd": self.body(audio=base64.b64encode(b"abc").decode()),
            "audio too long": self.body(audio=base64.b64encode(bytes(MAX_AUDIO_BYTES + 2)).decode()),
            "language null": self.body(language=None),
            "language unknown": self.body(language="xx"),
            "a command": body(),
            "allowAi": self.body(allowAi=False),
            "choices": self.body(choices=[]),
            "anything else": self.body(prompt="x"),
        }.items():
            with self.subTest(name), self.assertRaises(BadRequest):
                parse_rehearsal(sent)


class LanguageTests(unittest.TestCase):
    def test_codes(self):
        for value, code in {"auto": "auto", "EN": "en", "nb": "no", "nb-NO": "no", "en_US": "en", "xx": None}.items():
            self.assertEqual(normalize_language(value), code, value)

    def test_only_allowed_languages_are_picked(self):
        self.assertEqual(pick_language({"de": 0.7, "en": 0.2, "no": 0.1}, ("en", "no")), ("en", 0.2))

    def test_norwegian_heard_as_a_neighbour_is_norwegian(self):
        heard = {"da": 0.4, "en": 0.35, "no": 0.2}
        self.assertEqual(pick_language(heard, ("en", "no"))[0], "no")
        self.assertEqual(pick_language(heard, ("en", "no", "da"))[0], "da")
