"""The deterministic step: a command said word for word needs no model."""

import unicodedata
from collections.abc import Sequence
from dataclasses import dataclass

from .protocol import Choice

# Words around a command that do not change it, English and Norwegian. Never add one that could
# ("not", "un", "all"): what is left must still be the whole command.
_FILLERS = tuple(
    tuple(filler.split())
    for filler in ("vær så snill", "er du snill", "please", "okay", "ok", "hey", "hei", "takk", "thanks", "um", "uh", "eh")
)
_APOSTROPHES = "'’ʼ`"


@dataclass(frozen=True)
class Matched:
    id: int


@dataclass(frozen=True)
class Ambiguous:
    """Several choices read the same, so no model could tell them apart either."""


@dataclass(frozen=True)
class Unmatched:
    pass


def normalize(text: str) -> str:
    """Lower case words with single spaces. Letters keep their marks: å and a are different letters."""
    out = []
    for char in unicodedata.normalize("NFKC", text).casefold():
        if char in _APOSTROPHES:
            continue
        out.append(char if unicodedata.category(char)[0] in "LMN" else " ")
    return " ".join("".join(out).split())


def _without_fillers(text: str) -> str:
    words = tuple(text.split())
    trimmed = True
    while trimmed:
        trimmed = False
        for filler in _FILLERS:
            n = len(filler)
            if words[:n] == filler:
                words, trimmed = words[n:], True
            elif words[-n:] == filler:
                words, trimmed = words[:-n], True
    return " ".join(words)


def match(transcript: str, choices: Sequence[Choice]) -> Matched | Ambiguous | Unmatched:
    """The one choice whose phrase is what was said: word for word, then without fillers, then without
    spaces ("friendlist" for "friend list"). It never looks for a phrase inside a sentence, as "do not
    mute" holds "mute"."""
    said = normalize(transcript)
    trimmed = _without_fillers(said)
    phrases = [(choice.id, normalize(choice.phrase)) for choice in choices]
    for heard, joined in ((said, False), (trimmed, False), (trimmed.replace(" ", ""), True)):
        if not heard:
            continue
        ids = [id for id, phrase in phrases if (phrase.replace(" ", "") if joined else phrase) == heard]
        if len(ids) == 1:
            return Matched(ids[0])
        if ids:
            return Ambiguous()
    return Unmatched()
