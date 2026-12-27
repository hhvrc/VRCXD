"""The bodies of POST /v1/command and /v1/rehearse: their limits and their validation."""

import base64
import binascii
import json
from dataclasses import dataclass, field

from .languages import normalize_language

SAMPLE_RATE = 16_000
MAX_SECONDS = 8
MAX_AUDIO_BYTES = SAMPLE_RATE * 2 * MAX_SECONDS
MAX_CHOICES = 256
MAX_PHRASE_LENGTH = 160
# The longest audio in base64 is 341 336 bytes, and 256 phrases of 160 characters, each written as
# two \uXXXX escapes, are 491 520. The Caddyfile has the same limit.
MAX_BODY_BYTES = 1_000_000


# The coordinator supplies the prior state. No model decision can authorize a command.
DIALOGUE = {
    "fresh": ("independent", "fiction"),
    "chat": ("independent", "fiction", "chat_followup", "contextual_lookup"),
    "lookup": ("independent", "fiction", "contextual_lookup"),
    "research": ("independent", "fiction", "contextual_lookup", "extend_research"),
    "scene": ("fiction", "leave_scene", "unrelated_question"),
}


class BadRequest(Exception):
    """The request breaks the contract. The message never quotes what was sent."""


@dataclass(frozen=True)
class Choice:
    id: int
    phrase: str


@dataclass(frozen=True)
class Command:
    # Out of repr, so that nothing which prints a command shows what was said or offered.
    audio: bytes = field(repr=False)
    choices: tuple[Choice, ...] = field(repr=False)
    language: str
    allow_ai: bool


@dataclass(frozen=True)
class Rehearsal:
    audio: bytes = field(repr=False)
    language: str


def parse_answer(body: bytes) -> tuple[str, bool]:
    data = _object(body)
    if "facts" not in data:
        return parse_question(body), False
    facts = data.pop("facts")
    snapshot = isinstance(facts, list) and facts and isinstance(facts[-1], dict) and set(facts[-1]) == {"liveAvatar"}
    if not isinstance(facts, list) or len(facts) > (3 if snapshot else 2) or len(json.dumps(facts, ensure_ascii=False)) > 6000:
        raise BadRequest("invalid facts")
    question = parse_question(json.dumps(data).encode())
    if not facts:
        return question, False
    return json.dumps({"question": question, "facts": facts}, ensure_ascii=False, separators=(",", ":")), not (snapshot and len(facts) == 1)


def parse_question(body: bytes) -> str:
    data = _object(body)
    text = data.get("text")
    if data.keys() != {"allowAi", "text"} or data["allowAi"] is not True:
        raise BadRequest("explicit AI consent required")
    if not isinstance(text, str) or not 1 <= len(text.strip()) <= 1024:
        raise BadRequest("invalid question")
    return text.strip()


def parse_command(body: bytes) -> Command:
    data = _object(body)

    # Only a literal true turns the model on; anything else that is not a boolean is an error.
    allow_ai = data.get("allowAi", False)
    if not isinstance(allow_ai, bool):
        raise BadRequest("allowAi is not a boolean")
    language = _language(data.get("language"))
    return Command(_audio(data.get("audio")), _choices(data.get("choices")), language, allow_ai)


def parse_rehearsal(body: bytes) -> Rehearsal:
    data = _object(body)
    # Nothing else is taken, so that a command sent here by mistake is refused and not half obeyed.
    if data.keys() != {"audio", "language"}:
        raise BadRequest("the body is not exactly audio and language")
    language = _language(data["language"])
    return Rehearsal(_audio(data["audio"]), language)


def _object(body: bytes) -> dict:
    try:
        data = json.loads(body)
    except (ValueError, RecursionError):
        raise BadRequest("the body is not JSON") from None
    if not isinstance(data, dict):
        raise BadRequest("the body is not an object")
    return data


def _language(value: object) -> str:
    code = normalize_language(value) if isinstance(value, str) else None
    if code is None:
        raise BadRequest("language is not auto or a known language code")
    return code


def _audio(value: object) -> bytes:
    if not isinstance(value, str):
        raise BadRequest("audio is not a string")
    try:
        audio = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError):
        raise BadRequest("audio is not base64") from None
    if len(audio) > MAX_AUDIO_BYTES:
        raise BadRequest(f"audio is longer than {MAX_SECONDS} seconds")
    if len(audio) % 2:
        raise BadRequest("audio is not whole 16 bit samples")
    return audio


def _choices(value: object) -> tuple[Choice, ...]:
    if not isinstance(value, list) or len(value) > MAX_CHOICES:
        raise BadRequest(f"choices is not a list of at most {MAX_CHOICES}")
    choices = []
    for item in value:
        if not isinstance(item, dict):
            raise BadRequest("a choice is not an object")
        id, phrase = item.get("id"), item.get("phrase")
        # bool is an int in Python, and true is not an id.
        if type(id) is not int or not 0 <= id <= 255:
            raise BadRequest("a choice's id is not a whole number from 0 to 255")
        if not isinstance(phrase, str) or not phrase.strip() or len(phrase) > MAX_PHRASE_LENGTH:
            raise BadRequest(f"a choice's phrase is not text of 1 to {MAX_PHRASE_LENGTH} characters")
        # Half of a surrogate pair is valid JSON, but cannot be sent on as UTF-8.
        if any("\ud800" <= c <= "\udfff" for c in phrase):
            raise BadRequest("a choice's phrase is not valid Unicode")
        choices.append(Choice(id, phrase))
    if len({choice.id for choice in choices}) != len(choices):
        raise BadRequest("two choices have the same id")
    return tuple(choices)
