"""Speak a short page of the scoped MCP projection. Keep names in exactly the order spoken."""

import re
from dataclasses import dataclass, field

_PRIVATE = re.compile(r"\b(?:usr|wrld|avtr|grp|inst|file)_[\w-]+|~\w+\(|https?://", re.I)


@dataclass
class Answer:
    text: str
    people: list[str] = field(default_factory=list)
    room: str | None = None
    ambiguous: bool = False


def name_of(row: dict, key="displayName") -> str:
    value = row.get(key)
    if not isinstance(value, str) or _PRIVATE.search(value):
        return ""
    return " ".join("".join(c if c.isprintable() else " " for c in value).split())[:40]


def _page(data: dict) -> tuple[list[dict], int]:
    rows, total = data["items"], data["total"]
    if not isinstance(rows, list) or type(total) is not int or total < len(rows) or (total > 0 and not rows):
        raise ValueError("invalid page")
    if not all(isinstance(row, dict) for row in rows):
        raise ValueError("invalid item")
    return rows, total


def _names(rows, total, key="displayName"):
    people = []
    for row in rows:
        name = name_of(row, key)
        if not name:
            continue
        if len(people) >= 3 or (people and len(", ".join([*people, name])) > 60):
            break
        people.append(name)
    labels = list(people)
    if len(people) < total:
        labels.append(f"{total - len(people)} more" if people else f"{total} without stored names")
    return (", ".join(labels[:-1]) + " and " + labels[-1] if len(labels) > 1 else labels[0]), people


async def lookup(intent, name, call) -> Answer | None:
    if intent in ("avatar", "avatars"):
        data = await call("get_my_avatars", limit=5, **({"name": name} if name else {}))
        if intent == "avatar" and not name:
            current = name_of(data.get("current", {}), "name")
            return Answer(f"You're wearing {current}." if current else "I don't know your current avatar.")
        rows, total = _page(data["avatars"])
        if not total:
            return Answer("I couldn't find a matching avatar.")
        labels, _ = _names(rows, total, "name")
        return Answer(f"I found {labels}.")

    if intent not in ("world", "people", "familiar", "online", "joinable", "locate"):
        return None
    topic = "people" if intent == "familiar" else intent
    options = {}
    if intent == "familiar":
        options["metBeforeOnly"] = True
    if name and intent in ("online", "joinable", "locate"):
        topic = "locate"
        options["name"] = name
    if topic == "locate" and not name:
        return Answer("Which friend?", ambiguous=True)
    data = await call("get_voice_context", topic=topic, limit=5, **options)
    if data.get("topic") != topic:
        raise ValueError("unexpected topic")
    if topic in ("world", "people"):
        room = data.get("room")
        if not room:
            return Answer("I don't see you in a world right now.", room="")
        partial = room.get("source") != "game_log"
        key = room.get("joinedAt") or name_of(room, "worldName")
        if topic == "world":
            world = name_of(room, "worldName")
            if not world:
                return Answer("I can't tell which world you're in.", room=key)
            prefix = "Your last presence shows" if partial else "You're in"
            return Answer(f"{prefix} {world}.", room=key)
        rows, total = _page(data["people"])
        if not total:
            if partial:
                return Answer("My view of this lobby is incomplete. I can't verify anyone else.", room=key)
            return Answer("I found no previous encounters here." if intent == "familiar"
                          else "I don't see anyone else here.", room=key)
        names, people = _names(rows, total)
        prefix = "You've met before" if intent == "familiar" else "Here"
        caveat = " I can only see part of this lobby." if partial else ""
        return Answer(f"{prefix}: {names}.{caveat}", people, key)

    rows, total = _page(data["friends"])
    if topic == "locate":
        if not total:
            return Answer("I couldn't match that friend.")
        if total > 1:
            labels, people = _names(rows, total)
            return Answer(f"Which friend did you mean? {labels}?", people, ambiguous=True)
        person = rows[0]
        who, world = name_of(person), name_of(person, "worldName")
        if not who:
            return Answer("I can't identify that friend.")
        where = {"offline": "offline", "here": "here with you", "private": "in a private instance",
                 "website": "active outside the game", "traveling": "traveling",
                 "world": f"in {world}" if world else "in a world I can't name"}.get(person.get("whereabouts"))
        if not where:
            return Answer(f"I can't see where {who} is.", [who])
        return Answer(f"{who} is {where}.", [who])
    if not total:
        return Answer("I don't see a clearly joinable friend." if topic == "joinable" else "No friends are in the game.")
    labels, people = _names(rows, total)
    if topic == "joinable":
        return Answer(f"You may be able to join {labels}.", people)
    return Answer(f"{total} online: {labels}.", people)
