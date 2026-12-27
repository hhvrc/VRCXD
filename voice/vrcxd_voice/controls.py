"""Which spoken lines are requests for the PC. This only decides who gets the transcript: nothing here
runs a control, and no language model is asked. The PC matches the whole line itself and refuses what
it does not know, so a line that arrives there by mistake changes nothing. The wordings are those of
the agent's `commands/discovery/controls.rs`."""

import re

from .matcher import normalize

_UNITS = ("zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen "
          "sixteen seventeen eighteen nineteen").split()
_TENS = "twenty thirty forty fifty sixty seventy eighty ninety".split()
_DIGITS = {word: n for n, word in enumerate(_UNITS)} | {word: (n + 2) * 10 for n, word in enumerate(_TENS)}
_NUMBER = rf"(?:\d+(?: \d+)?|(?:a )?(?:{'|'.join([*_DIGITS, 'hundred'])})(?: (?:{'|'.join([*_DIGITS, 'hundred'])}))*)"
_AMOUNT = rf"(?:{_NUMBER}(?: percent)?|half(?:way)?|full|max(?:imum)?|min(?:imum)?)"

PREFACE = re.compile(r"^(?:(?:hey|hi|hello|please|ok|okay|hei|claude) )+")
_LEAD = re.compile(r"^(?:(?:can|could|would|will) you )?(?:(?:please|just) )*")
_TAIL = re.compile(r"(?: (?:please|now|thanks|thank you|for me|again))+$")

ACTION = re.compile(r"^(?:(?:can|could|would) you )?(?:please )?(?:toggle|toggled|tuggled|draft chatbox|set eye height|take a photo|take a picture|shortcut|join|wear|change|switch|(?:launch|start) (?:vr ?chat|the game)|close|quit|"
                    r"save|load|put on|put me|mute|unmute|cancel|confirm|undo|forget|remember|open|take me|"
                    r"swap|use my avatar|exit vrchat|do not disturb|turn on|turn off|ta på|bytt|"
                    r"i feel|im feeling|i am feeling|im bored|can you hear me|test)\b")
# Only a transcript can reach the desktop. The model never receives a game execution receipt.
_CONTROL = re.compile(
    r"^(?:(?:can|could|would) you )?(?:please )?(?:"
    r"(?:type|write|put|draft|use)\b.*\b(?:text ?box|chat ?box)\b|"
    r"turn .+ (?:on|off)(?: please)?$)"
)
# Keeps the sign and the decimals that normalizing drops, so the PC gets to refuse them.
_LEVEL = re.compile(r".{1,80} to [+-]?[\d.,]+\s*(?:%|percent)(?: please)?[.?!]*", re.I)

# A line that starts or reads like this tells or asks something, whatever it ends with.
_SENTENCE = re.compile(
    r"^(?:(?:how|what|why|when|who|where|which|there|that|it|he|she)s?|if|do|does|did|dont|should|shall|may|can|could|would|will|"
    r"has|have|i|im|ive|id|ill|we|were|you|youre|they|theyre|anyone|anybody|someone|somebody|everyone|friends?|"
    r"tell|say|explain|count|compare|talk|lets|so|and|but|because)\b"
    r"|\b(?:is|isnt|are|arent|was|wasnt|were|am|be|not|dont|never|no|went|from|between)\b"
)
# What comes before “on” and “off” when neither has to do with a switch.
_IDIOM = frozenset(
    "take hold hang come go going goes move moving carry keep rock log logged sign lay head back right early later "
    "way day week night time piss fuck buzz show showing kick dead spot and or later play game".split())
_NAME = r"\S+(?: \S+){0,4}"
_OWN = r"(?:(?:my|the|this|that|your) )"

_DIRECT = re.compile(
    rf"(?:take off (?!for |to |in |from |at |on ){_NAME}"
    rf"|put {_OWN}{_NAME} (?:on|off|back|back on)"
    rf"|(?:set|turn|dim|raise|lower|slide|bring|crank) {_NAME}? (?:to|at) {_AMOUNT}"
    rf"|{_NAME} (?:to|at) {_NUMBER} percent"
    r"|revert(?: (?:it|that|this|them))?"
    r"|(?:put|turn|bring) (?:it|that|this|them) back(?: (?:on|off|to normal|how it was))?"
    rf"|(?:go|take me) back to {_OWN}?(?:last|previous|old|other|original) (?:avatar|outfit|look|one))"
)
_SWITCHED = re.compile(rf"(?:take )?({_NAME}) (?:on|off)")

# These say enough only about a control the avatar is known to have, and of a kind that takes them:
# the name of a slider alone says nothing to do. “Hair two” is often heard as “hair to”.
_KINDS = ("bool", "int", "float")
_NAMED = (
    (re.compile(rf"({_NAME})"), ("bool",)),
    (re.compile(rf"(?:(?:set|make|use|pick|select|choose) )?({_NAME}?)(?: (?:up|down|to|at|number|option))* {_AMOUNT}"),
     ("int", "float")),
    (re.compile(rf"({_NAME}) (?:to|too|for)"), ("int",)),
    (re.compile(rf"(?:show|hide|enable|disable|remove|activate|deactivate|flip) ({_NAME})"), _KINDS),
    (re.compile(rf"set ({_NAME}?) to {_NAME}"), _KINDS),
)
# Creators name switches anything, and a reply in a conversation must not flip one.
_REPLIES = frozenset(
    "yes yeah yep nope no ok okay sure maybe hello hey hi bye goodbye thanks thank you cool nice wow great good bad "
    "more continue next stop cancel status help sorry really right wrong exactly true false please nothing".split())


def _tidy(words):
    return _TAIL.sub("", _LEAD.sub("", words))


def _asks(words, transcript):
    # “Could you take my jacket off?” is a request. “Jacket off?” may be a question about it.
    return transcript.rstrip().endswith("?") and not re.match(r"(?:(?:can|could|would|will) you|please|take)\b", words)


def explicit(words, transcript):
    """Whether the words ask for something in the game, whichever avatar is worn."""
    if ACTION.match(words) or _CONTROL.match(words):
        return True
    line = _tidy(words)
    if not line or _SENTENCE.search(line):
        return False
    if _LEVEL.fullmatch(transcript.strip()) or _DIRECT.fullmatch(line):
        return True
    switched = _SWITCHED.fullmatch(line)
    return bool(switched and not _asks(words, transcript)
                and not _IDIOM.intersection(switched[1].split()))


def _spelled(name):
    # “Hair Style 2”, “hairstyle two” and “hair style 2” are one name, as on the PC spaces do not count.
    # Normalizing drops the “&” of “Hats & More”, so a spoken “and” has to go too.
    return "".join(str(_DIGITS.get(word, word)) for word in normalize(name).split() if word != "and")


def mentions(words, transcript):
    """The spelled names and kinds of which one has to be a control for the line to be a request, or
    nothing when the line is a question or a reply whatever the avatar has."""
    line = _tidy(words)
    if _asks(words, transcript) or _SENTENCE.search(line) or line in _REPLIES:
        return frozenset()
    # A control can be called “my hat” itself, so both readings count.
    return frozenset(
        pair for pattern, kinds in _NAMED if (match := pattern.fullmatch(line)) for kind in kinds
        for pair in spelled((match[1], re.sub(rf"^{_OWN}", "", match[1])), kind))


def spelled(names, kind="bool"):
    return frozenset((name, kind) for text in names if isinstance(text, str) and (name := _spelled(text)))


def catalogue_names(data):
    """Names and aliases of the live catalogue, also with their menu in front. They are only
    compared with what was said, never sent on."""
    controls = data.get("controls")
    rows = controls.get("items") if isinstance(controls, dict) else controls
    if not isinstance(rows, list):
        return frozenset()
    found = set()
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") not in _KINDS:
            continue
        names = [name for name in (row.get("name"), *(row.get("aliases") or ())) if isinstance(name, str)]
        menu = str(row.get("menu") or "").rpartition("›")[2]
        found |= spelled([*names, *(f"{menu} {name}" for name in names)], row["kind"])
    return frozenset(found)
