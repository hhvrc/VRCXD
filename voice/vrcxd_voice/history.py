"""Short spoken answers about the past, from VRCXD's read-only MCP tools.

Each intent makes one call. The answer is worded here from the result's numbers and names: the tools' own
summaries are written for reading, and can hold an id where a name was never stored.
"""

import re
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime
from typing import Any

Call = Callable[[str, dict[str, Any]], Awaitable[Any]]

# Only these kinds can reach the scoped get_social_context tool.
KINDS = frozenset(
    {"encounters", "activity", "copresence", "companions", "fading", "invites"}
)

_MAX_LENGTH = 220
_MAX_NAME = 32
_MOST_ROWS = 200  # The most the tools return.
_ID = re.compile(r"\b(?:usr|wrld|avtr|grp)_[\w-]+", re.IGNORECASE)


async def lookup(intent: str, name: str, call: Call) -> str | None:
    """The answer, or None for an unknown intent or a result that is not understood.

    An error from call, such as the tool's own for a name nobody has, is left to the caller.
    """
    answer = _INTENTS.get(intent)
    if answer is None:
        return None
    try:
        text = await answer(" ".join(name.split()), _Tools(call))
    except _Unclear as unclear:
        text = str(unclear)
    except _BadResult:
        return None
    return _shorten(text, _MAX_LENGTH)


class _BadResult(Exception):
    pass


class _Unclear(Exception):
    """The name fits several people. The message is the answer that says so."""


class _Tools:
    def __init__(self, call: Call) -> None:
        self._call = call

    async def result(self, tool: str, **arguments: Any) -> dict:
        data = await self._call(tool, arguments)
        if not isinstance(data, dict):
            raise _BadResult
        unclear = data.get("needsDisambiguation")
        if isinstance(unclear, dict):
            raise _several(_rows(unclear, "candidates"))
        result = data.get("result")
        if not isinstance(result, dict):
            raise _BadResult
        if tool == "companions" and isinstance(data.get("resolvedUser"), dict):
            result = {**result, "displayName": data["resolvedUser"].get("displayName")}
        return result


async def _encounter(name: str, tools: _Tools) -> str:
    if name:
        rows = _rows(await tools.result("encounters", user=name, limit=_MOST_ROWS))
        if not rows:
            return f"I have no record of you meeting {_say(name)}."
        row = _pick(rows, name)
    else:
        # Filter before limiting so a busy instance cannot hide the last friend.
        rows = _rows(await tools.result("encounters", timeWindow="all", audience="friends", limit=1))
        row = next((row for row in rows if row.get("isFriend") is True), None)
        if row is None:
            return "I found no friends among the people you met most recently."
    worlds = _rows(row, "worlds")
    world = _say(worlds[0].get("worldName"), "") if worlds else ""
    who = _person(row)
    met = f"You last met {who}" if name else f"The last friend you met was {who},"
    return f"{met} {_ago(row.get('lastSeen'))}{f' in {world}' if world else ''}."


async def _activity(_: str, tools: _Tools) -> str:
    result = await tools.result("activity", timeWindow="7d", limit=1)
    totals = result.get("totals")
    if not isinstance(totals, dict):
        raise _BadResult
    played = _number(totals, "playtimeMs")
    if played == 0:
        return "Your game log shows no playtime in the last 7 days."
    text = f"In the last 7 days you played for {_duration(played)} on {_count(_number(totals, 'activeDays'), 'day')}."
    worlds = _rows(result, "topWorlds")
    world = _say(worlds[0].get("worldName"), "") if worlds else ""
    return f"{text} Your top world was {world}." if world else text


async def _companions(name: str, tools: _Tools) -> str:
    if name:
        result = await tools.result("companions", user=name, limit=3)
        rows, who = _rows(result), _person(result)
        if not rows:
            return f"I haven't seen anyone else with {who}."
        return f"{who} is most often seen with {_list([_person(row) for row in rows], 'and')}."
    rows = _rows(await tools.result("copresence", timeWindow="30d", audience="friends", limit=3))
    if not rows:
        return "Your game log shows no time with friends in the last 30 days."
    text = f"In the last 30 days you spent the most time with {_person(rows[0])}, {_duration(_number(rows[0], 'timeMs'))}."
    return f"{text} Next: {_list([_person(row) for row in rows[1:]], 'and')}." if rows[1:] else text


async def _fading(name: str, tools: _Tools) -> str:
    if name:
        # The tool lists only the friends whose time together dropped; when they were last met answers for anyone.
        return await _encounter(name, tools)
    rows = _rows(await tools.result("fading", timeWindow="30d", limit=_MOST_ROWS))
    if not rows:
        return "No friends stand out as fading in the last 30 days."
    unseen = [row for row in rows if _number(row, "timeMs") == 0]
    if unseen:
        text = f"You haven't met {_list([_person(row) for row in unseen[:3]], 'or')} in the last 30 days."
        return f"{text} {_person(unseen[0])} was last seen {_ago(unseen[0].get('lastSeenTogether'))}."
    row = rows[0]
    return (
        f"You've seen less of {_person(row)}: {_duration(_number(row, 'timeMs'))} in the last 30 days, "
        f"down from {_duration(_number(row, 'previousTimeMs'))}."
    )


async def _invites(name: str, tools: _Tools) -> str:
    rows = _rows(await tools.result("invites", timeWindow="30d", limit=_MOST_ROWS, **({"user": name} if name else {})))
    if name:
        wanted = name.casefold()
        rows = [row for row in rows if wanted in str(row.get("displayName")).casefold()]
        if not rows:
            return f"I found no invites from {_say(name)} in the last 30 days."
        row = _pick(rows, name)
        return (
            f"In the last 30 days, {_person(row)} sent you {_count(_number(row, 'invitesReceived'), 'invite')} "
            f"and {_count(_number(row, 'inviteRequestsReceived'), 'invite request')}."
        )
    # The tool ranks by everything, invites the account sent included.
    received = [row for row in rows if _number(row, "invitesReceived") > 0]
    if not received:
        return "I found no invites to you in the last 30 days."
    received.sort(key=lambda row: -_number(row, "invitesReceived"))
    first = received[0]
    text = f"In the last 30 days, {_person(first)} invited you the most, {_count(_number(first, 'invitesReceived'), 'time')}."
    return f"{text} Next: {_list([_person(row) for row in received[1:3]], 'and')}." if received[1:] else text


_INTENTS: dict[str, Callable[[str, _Tools], Awaitable[str]]] = {
    "encounter": _encounter,
    "activity": _activity,
    "companions": _companions,
    "fading": _fading,
    "invites": _invites,
}


def _rows(data: dict, key: str = "rows") -> list[dict]:
    rows = data.get(key)
    if not isinstance(rows, list) or not all(isinstance(row, dict) for row in rows):
        raise _BadResult
    return rows


def _number(row: dict, key: str) -> int:
    value = row.get(key)
    if isinstance(value, bool) or not isinstance(value, int | float):
        raise _BadResult
    return int(value)


def _pick(rows: list[dict], name: str) -> dict:
    """The one a part of a name means: the exact name, the only match, or the only friend among them."""
    exact = [row for row in rows if str(row.get("displayName")).casefold() == name.casefold()]
    friends = [row for row in rows if row.get("isFriend") is True]
    for group in (exact, rows, friends):
        if len(group) == 1:
            return group[0]
    raise _several(rows)


def _several(rows: list[dict]) -> _Unclear:
    names = [_person(row) for row in rows[:3]]
    return _Unclear(f"Several people match, such as {_list(names, 'and')}. Which one?" if names else "Several people match that name.")


def _person(row: dict) -> str:
    return _say(row.get("displayName"), "someone")


def _say(value: Any, fallback: str = "that person") -> str:
    """A name fit to be spoken. The server answers with the id where it has no name."""
    text = _ID.sub("", value) if isinstance(value, str) else ""
    text = " ".join("".join(c if c.isprintable() else " " for c in text).split())
    return _shorten(text, _MAX_NAME) or fallback


def _shorten(text: str, limit: int) -> str:
    if len(text) <= limit:
        return text
    cut = text[: limit - 1]
    return (cut.rsplit(" ", 1)[0] if " " in cut else cut).rstrip(" ,.:") + "…"


def _list(names: list[str], word: str) -> str:
    return names[0] if len(names) == 1 else f"{', '.join(names[:-1])} {word} {names[-1]}"


def _count(number: int, noun: str) -> str:
    return f"{number} {noun}" if number == 1 else f"{number} {noun}s"


def _duration(milliseconds: int) -> str:
    minutes = round(milliseconds / 60_000)
    if minutes < 1:
        return "under a minute"
    if minutes < 60:
        return _count(minutes, "minute")
    if minutes < 600 and minutes % 60:
        return f"{_count(minutes // 60, 'hour')} and {_count(minutes % 60, 'minute')}"
    return _count(round(minutes / 60), "hour")


def _now() -> datetime:
    return datetime.now(UTC)


def _ago(value: Any) -> str:
    """How long ago, not a date: the worker does not know the speaker's time zone."""
    try:
        then = datetime.fromisoformat(value)
        minutes = int((_now() - then).total_seconds() // 60)
    except (TypeError, ValueError):
        raise _BadResult from None
    if minutes < 5:
        return "just now"
    for size, noun, until in ((1, "minute", 60), (60, "hour", 48), (1440, "day", 14), (10080, "week", 9), (43830, "month", 24)):
        if minutes // size < until:
            return f"{_count(minutes // size, noun)} ago"
    return f"{_count(minutes // 525_960, 'year')} ago"
