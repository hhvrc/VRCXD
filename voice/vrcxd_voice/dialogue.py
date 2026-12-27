"""What the last minute of conversation was about, so "the second one" has somebody to mean.

It holds names in memory only and decides what is asked, never what is done: a sentence it does not know
word for word is None, and no answer is ever a command. The names stay here; the model is told the intent.
"""

import re
import time
from collections.abc import Sequence
from dataclasses import dataclass

from .chooser import INTENTS
from .matcher import normalize

SECONDS = 60
FAMILIAR = "familiar"
_KNOWN = frozenset(INTENTS) | {FAMILIAR}

_PLACE = r"(?:here|in here|in (?:this|the|my) (?:room|world|lobby|instance))"
_STED = r"(?:her|her inne|i (?:dette rommet|rommet|denne verdenen|verdenen|lobbyen|denne lobbyen))"
_I_HAVE = r"(?:have i|i have|ive)"
_MET = r"(?:met|seen|played with|hung out with|been with)"
_MOTT = r"(?:møtt|sett|spilt med|vært med)"

# Whole sentences, after normalize and without the words around them.
_QUESTIONS: tuple[tuple[str, re.Pattern[str]], ...] = tuple((intent, re.compile(pattern)) for intent, pattern in (
    (FAMILIAR, rf"who {_I_HAVE} {_MET} {_PLACE} before"),
    (FAMILIAR, rf"(?:who|which (?:people|players|friends|ones)) {_PLACE} {_I_HAVE} {_MET} before"),
    (FAMILIAR, rf"(?:whos|who is) {_PLACE} (?:that |who )?{_I_HAVE} {_MET} before"),
    (FAMILIAR, rf"(?:who|which) of (?:them|these people) {_I_HAVE} {_MET} before"),
    (FAMILIAR, rf"have i {_MET} (?:anyone|anybody|someone|any of (?:them|these people))(?: {_PLACE})? before"),
    (FAMILIAR, rf"do i know (?:anyone|anybody|someone) {_PLACE}"),
    (FAMILIAR, rf"hvem har jeg {_MOTT} {_STED} før"),
    (FAMILIAR, rf"hvem (?:{_STED}|av dem) har jeg {_MOTT} før"),
    (FAMILIAR, rf"hvem er {_STED} som jeg har {_MOTT} før"),
    (FAMILIAR, rf"har jeg {_MOTT} noen (?:{_STED}|av dem) før"),
    (FAMILIAR, rf"kjenner jeg noen {_STED}"),
    ("people", rf"(?:whos|who is|who else is) {_PLACE}|hvem (?:andre )?er {_STED}"),
    ("population", rf"how many (?:other )?(?:people|players)(?: are (?:there )?)? ?{_PLACE}|how full is this (?:room|lobby)"),
    ("friends_here", rf"(?:which of my friends are|which friends are|are any of my friends|how many friends are) {_PLACE}"),
    ("author", r"who (?:made|created|built) (?:this|the current) world|who made this"),
    ("access", r"what (?:type|kind) of (?:instance|lobby) is this|is this (?:instance |lobby )?(?:private|public)"),
    ("room_duration", r"(?:how long (?:have (?:i|we) been|has it been since (?:i|we) joined)|how much time have i spent) "
                      r"(?:here|(?:in |inside )?(?:(?:this|the|my) )?(?:current )?(?:room|world|lobby|instance))(?: so far)?|"
                      r"hvor lenge har (?:jeg|vi) vært (?:her|i (?:denne )?(?:lobbyen|verdenen))"),
    ("session_duration", r"how long (?:have i been (?:online|on|playing|in game|logged in|on line)(?: (?:in |on )?vr ?chat)?|"
                         r"have i been in vr ?chat|has (?:my |this )?(?:current )?(?:game|session) (?:been running|lasted))"
                         r"(?: so far| this session)?|hvor lenge har jeg vært (?:pålogget|online|i vr ?chat)"),
    ("world", r"where am i|(?:what|which) world (?:am i|is this|are we)(?: in)?|hvor er (?:jeg|vi)|"
              r"hvilken verden er (?:jeg|vi|dette)(?: i)?"),
    ("online", r"(?:whos|who is|which (?:of my )?friends are|are any(?: of my)? friends) online|"
               r"where are my friends|hvem er (?:på|pålogget|online)|"
               r"hvilke venner er (?:på|pålogget|online)|hvor er vennene mine"),
    ("joinable", r"who can i join|can i join (?:anyone|anybody|someone)|(?:hvem kan jeg|kan jeg) bli med(?: noen)?"),
    ("avatar", r"(?:what|which) avatar am i (?:wearing|using|in)|(?:whats|what is) my avatar|what am i wearing|"
               r"hvilken avatar (?:har jeg på(?: meg)?|bruker jeg)|hva har jeg på meg"),
    ("avatars", r"(?:what|which) avatars do i have|hvilke avatarer har jeg"),
    ("activity", r"how much have i played(?: this week)?|hvor mye har jeg spilt(?: denne uken| denne uka)?"),
    ("companions", r"who do i (?:hang out|play|spend(?: the)? most time) with(?: the)?(?: most)?|"
                   r"hvem (?:spiller|henger) jeg mest med"),
    ("fading", r"(?:who|which friends) (?:have i|ive) (?:not seen|seen less of) lately|"
               r"hvem har jeg ikke sett på en stund"),
    ("invites", r"who (?:has )?invited me|hvem (?:har invitert|inviterte) meg"),
))

# "Can I join Sam?" asks where Sam is. It must never join anyone.
_ABOUT_SOMEONE: tuple[tuple[str, re.Pattern[str]], ...] = tuple((intent, re.compile(pattern)) for intent, pattern in (
    ("locate", r"(?:what is|whats|what are) (?P<who>.+?) (?:up to|doing)|hva gjør (?P<norwegian>.+)"),
    ("locate", r"(?:where is|where are|wheres|hvor er) (?P<who>.+)"),
    ("locate", r"(?:is|are|er) (?P<who>.+) (?:online|pålogget|på nett)"),
    ("locate", r"can i join (?P<who>.+?)(?: later| today| tonight)?"),
    ("locate", r"kan jeg bli med (?P<who>.+?)(?: senere| i dag| i kveld)?"),
    ("encounter", r"when did i last (?:see|meet|play with|hang out with) (?P<who>.+)"),
    ("encounter", r"when did i (?:see|meet|play with|hang out with) (?P<who>.+) last"),
    ("encounter", r"when was the last time i (?:saw|met|played with|hung out with) (?P<who>.+)"),
    ("encounter", rf"have i {_MET} (?P<who>.+) before"),
    ("encounter", r"når (?:så|møtte|traff) jeg (?P<who>.+) sist"),
    ("encounter", r"når (?:så|møtte|traff) jeg sist (?P<who>.+)"),
    ("encounter", r"når var sist(?: gang)? jeg (?:så|møtte|traff) (?P<who>.+)"),
    ("encounter", rf"har jeg {_MOTT} (?P<who>.+) før"),
    ("companions", r"who does (?P<who>.+) (?:hang out|play|spend time) with(?: the)?(?: most)?"),
    ("companions", r"hvem (?:henger|spiller) (?P<who>.+?)(?: mest)? med"),
    ("invites", r"has (?P<who>.+) invited me|har (?P<hvem>.+) invitert meg"),
))
_WHAT_ABOUT = re.compile(r"(?:what about|how about|hva med|enn) (?P<who>.+)")
_I_MEAN = re.compile(r"(?:i mean|i meant|jeg mener|jeg mente) (?P<who>.+)")
_AND = re.compile(r"(?:and|og) (?P<who>.+)")

# What "what about Sam?" asks when the last question was about nobody in particular.
_FOLLOW_UP = {
    "locate": "locate", "encounter": "encounter", "companions": "companions", "fading": "fading",
    "invites": "invites", "online": "locate", "joinable": "locate", "people": "locate", FAMILIAR: "encounter",
}

_LEADING = re.compile(r"(?:good (?:morning|evening)|hey|hi|hello|hei|hallo|heisann|okay|ok|um|uh|eh|so|and|og|"
                      r"please|well|tell me) ")
_TRAILING = re.compile(r" (?:vær så snill|er du snill|please|thanks|thank you|takk|right now|now|nå|then|da)")

_PRONOUN = re.compile(r"he|him|she|her|they|them|(?:this|that) (?:one|person|friend|player)|"
                      r"han|ham|hun|henne|hen|de|dem|vedkommende|denne personen|den personen")
_ORDINALS = {
    "first": 0, "1st": 0, "second": 1, "2nd": 1, "third": 2, "3rd": 2, "fourth": 3, "4th": 3, "fifth": 4, "5th": 4,
    "last": -1, "første": 0, "andre": 1, "tredje": 2, "fjerde": 3, "femte": 4, "siste": -1,
}
_NUMBERS = {word: index for index, words in enumerate(("one en 1", "two to 2", "three tre 3", "four fire 4", "five fem 5"))
            for word in words.split()}
_ORDINAL = re.compile(
    rf"(?:the |den )(?P<alone>{'|'.join(_ORDINALS)})|"
    rf"(?:the |den )?(?P<noun>{'|'.join(_ORDINALS)}) (?:one|person|friend|player|name|personen|vennen|spilleren|navnet)|"
    rf"(?:number|nummer) (?P<number>{'|'.join(_NUMBERS)})"
)
_OTHER = re.compile(r"the other(?: (?:one|person|friend|player))?")

# With one of these in it, what stands where a name would is a phrase for the model to read. "Not" is
# among them: a negated sentence is never answered as if it were not.
_NOT_A_NAME = frozenset(
    "a an the my me i you your we us it this that these those not dont no all both everyone everybody anyone anybody "
    "someone nobody friends people players avatar avatars world worlds room lobby today yesterday tomorrow tonight week "
    "month year last next to with if in on at of or and joining going switching changing wearing playing "
    "en et den det min mine mitt meg jeg du deg vi oss ikke alle begge noen ingen venner folk avatarer verden verdenen "
    "rommet lobbyen dag går morgen kveld uke uken uka måned måneden år siste neste med hvis i på av eller og å som "
    "him her he she they them han ham hun henne hen de dem"
    .split()
)
_MOST_WORDS = 4


@dataclass(frozen=True)
class Ambiguity:
    """A known question about somebody it cannot tell. Without people, nobody was spoken of to choose from."""

    intent: str
    people: tuple[str, ...]


@dataclass(frozen=True)
class _Pending:
    question: Ambiguity
    at: float
    retried: bool = False


class Dialogue:
    """One pairing's conversation. The caller clears it on a disconnect, a cancel or a change of account or room."""

    def __init__(self) -> None:
        self.clear()

    def clear(self) -> None:
        self._intent = ""
        self._at = 0.0
        self._people: tuple[str, ...] = ()
        self._people_at = 0.0
        self._focus: tuple[str, ...] = ()
        self._room: str | None = None
        self._pending: _Pending | None = None
        # Why the latest resolve gave None, when it knew the question but not whom it is about.
        self.ambiguity: Ambiguity | None = None

    def remember(self, intent: str, name: str, people: list[str], room: str | None = None) -> None:
        """What was just answered: about whom, and the names in the order they were spoken."""
        if intent not in _KNOWN:
            self.clear()
            return
        self._expire()
        name = _clean(name)
        spoken = tuple(cleaned for person in people or () if (cleaned := _clean(person)))
        if room is not None:
            if self._room not in (None, room):
                self._people = ()
            self._room = room
        # An answer about one person of a list leaves the list standing, so "and the first one?" still counts in it.
        one_of_them = len(spoken) == 1 and spoken[0] in self._people and name == spoken[0]
        if spoken and not one_of_them:
            self._people, self._people_at = spoken, _now()
        if not spoken:
            self._focus = (name,) if name else ()
        else:
            self._focus = spoken if not name or name in spoken and len(spoken) == 1 else tuple(dict.fromkeys((name, *spoken)))
        self._intent, self._at = intent, _now()
        self._pending = self.ambiguity = None

    def context(self) -> str:
        """The last intent, or nothing. All the model may know of the conversation: never a name."""
        self._expire()
        return self._intent

    def ask(self, intent: str, people: Sequence[str]) -> None:
        """Waits for which of these people is meant, as after a lookup that found several of a name."""
        self._pending = _Pending(Ambiguity(intent, tuple(people)), _now()) if intent in _KNOWN else None

    def resolve(self, words: str) -> tuple[str, str] | None:
        """The intent and the name ("" for none) asked for. After None, see ambiguity: when it is set, ask which
        person is meant, and the next resolve takes the answer; when it is not, the words are not known here."""
        self._expire()
        self.ambiguity = None
        pending, self._pending = self._pending, None
        said = normalize(words) if isinstance(words, str) else ""
        plain = _plain(said)
        if not plain:
            return None

        if self._intent in ("room_duration", "session_duration"):
            if re.fullmatch(r"(?:what about |how about |just )?(?:in )?(?:this |the )?(?:lobby|room|world|instance|here)", plain):
                return "room_duration", ""
            if re.fullmatch(r"(?:what about |how about )?(?:overall|online|in total|this session|the whole session)", plain):
                return "session_duration", ""
        for intent, question in _QUESTIONS:
            if question.fullmatch(plain):
                return intent, ""
        for intent, question in _ABOUT_SOMEONE:
            if asked := question.fullmatch(plain):
                return self._about(intent, next(filter(None, asked.groups())), self._people)

        people = pending.question.people if pending else self._people
        intent = pending.question.intent if pending else _FOLLOW_UP.get(self._intent)
        if intent is None:
            return None
        asked = _WHAT_ABOUT.fullmatch(plain) or (_I_MEAN.fullmatch(plain) if pending else None)
        if asked:
            return self._about(intent, asked["who"], people, pending)
        if _ORDINAL.fullmatch(plain) or _OTHER.fullmatch(plain):
            return self._about(intent, plain, people, pending)
        # A name alone may be a command's own phrase, so it counts only as an answer or after "and".
        added = _AND.fullmatch(said)
        if (pending or added) and _named(plain, people):
            return self._about(intent, plain, people, pending)
        return None

    def _about(self, intent: str, who: str, people: tuple[str, ...],
               pending: _Pending | None = None) -> tuple[str, str] | None:
        found = self._person(who, people, pending is not None)
        if isinstance(found, str):
            return intent, found
        # Asked twice, it gives up rather than asking for ever.
        if found is not None and not (pending and pending.retried):
            self.ambiguity = Ambiguity(intent, found)
            self._pending = _Pending(self.ambiguity, _now(), pending is not None)
        return None

    def _person(self, who: str, people: tuple[str, ...], answering: bool) -> str | tuple[str, ...] | None:
        """The one meant, those it could be, or None for words that mean nobody."""
        if ordinal := _ORDINAL.fullmatch(who):
            word = ordinal["alone"] or ordinal["noun"]
            index = _ORDINALS[word] if word else _NUMBERS[ordinal["number"]]
            return people[index] if people and index < len(people) else people
        focus = people if answering else self._focus or people
        if _OTHER.fullmatch(who):
            others = [person for person in people if person not in focus]
            return others[0] if len(people) == 2 and len(others) == 1 else people
        if _PRONOUN.fullmatch(who):
            return focus[0] if len(focus) == 1 else focus
        named = _named(who, people)
        if named:
            return named[0] if len(named) == 1 else named
        parts = who.split()
        return who if len(parts) <= _MOST_WORDS and _NOT_A_NAME.isdisjoint(parts) else None

    def _expire(self) -> None:
        now = _now()
        if now - self._at >= SECONDS:
            self._intent, self._focus = "", ()
        if now - self._people_at >= SECONDS:
            self._people = ()
        if self._pending and now - self._pending.at >= SECONDS:
            self._pending = None


def _named(who: str, people: Sequence[str]) -> tuple[str, ...]:
    """Those spoken of whose name this is, or else has these words in it."""
    names = [(person, normalize(person)) for person in people]
    exact = tuple(person for person, name in names if name == who)
    return exact or tuple(person for person, name in names if f" {who} " in f" {name} ")


def _plain(said: str) -> str:
    """Without the greetings and fillers around it. One that is all there is stays."""
    while found := _LEADING.match(said):
        said = said[found.end():]
    while found := re.search(rf"{_TRAILING.pattern}$", said):
        said = said[: found.start()]
    return said


def _clean(name: object) -> str:
    return " ".join(name.split()) if isinstance(name, str) else ""


def _now() -> float:
    return time.monotonic()
