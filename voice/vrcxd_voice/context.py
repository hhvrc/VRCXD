"""Bounded, read-only context for a paired assistant. The model never supplies a URL or an account."""

import json
import re
from datetime import datetime

LIVE = ("current", "people", "online", "joinable", "locate")
SOCIAL = ("encounters", "activity", "copresence", "companions", "fading", "invites")
SOURCES = (*LIVE, "avatars", *SOCIAL)
WINDOWS = ("default", "today", "yesterday", "7d", "30d", "this week", "last week", "this month", "last month", "all")
_PRIVATE = re.compile(r"(?:usr|wrld|avtr|grp|file|inst|vrcxd_mcp)_[\w-]+|https?://\S+|~\w+\(", re.I)
_FIELDS = frozenset("""
    topic room worldName worldAuthor instanceType source gameRunning counts friends people current avatars
    items total truncated displayName name authorName isFriend isOwn isCurrent state whereabouts joinable
    metBefore previousEncounters matchedOn online active uncertain result rows totals streaks topWorlds
    resolvedUser needsDisambiguation candidates visits sessions activeDays playtimeMs encounters instances
    timeMs previousTimeMs worlds invitesReceived inviteRequestsReceived invitesSent inviteRequestsSent
    window label kind
""".split())
_TIMES = {"joinedAt", "gameStartedAt", "lastMetAt", "lastSeen", "lastSeenTogether", "since",
          "lastWornAt", "lastAt", "lastVisited", "firstSeen"}


def clean(text):
    return " ".join(_PRIVATE.sub("", text).split())


def validate(plan):
    if not isinstance(plan, dict) or set(plan) != {"reads"}:
        raise ValueError("invalid plan")
    reads = plan["reads"]
    if not isinstance(reads, list) or len(reads) > 2:
        raise ValueError("invalid reads")
    for read in reads:
        if not isinstance(read, dict) or set(read) != {"source", "name", "window"}:
            raise ValueError("unexpected argument")
        if read["source"] not in SOURCES or read["window"] not in WINDOWS:
            raise ValueError("unknown source or period")
        if not isinstance(read["name"], str) or len(read["name"]) > 80 or _PRIVATE.search(read["name"]):
            raise ValueError("invalid subject")
    unique = []
    for read in reads:
        source = read["source"]
        if source not in ("locate", "avatars", "encounters", "companions", "invites"):
            read = dict(read, name="")
        if source not in SOCIAL:
            read = dict(read, window="default")
        if read not in unique:
            unique.append(read)
    return unique


def _elapsed(start, now):
    try:
        since = datetime.fromisoformat(start)
        if since.tzinfo is not None and now >= since:
            minutes = int((now - since).total_seconds() // 60)
            return f"{minutes // 60}h {minutes % 60}m" if minutes else "under one minute"
    except (ValueError, TypeError):
        pass
    return None


def _project(value, now):
    if isinstance(value, list):
        return [_project(item, now) for item in value[:6]]
    if isinstance(value, dict):
        out = {}
        for key, item in value.items():
            if key in _TIMES:
                if elapsed := _elapsed(item, now):
                    out[key + "Ago"] = elapsed
            elif key in _FIELDS:
                out[key] = _project(item, now)
        return out
    return clean(value)[:80] if isinstance(value, str) else value


async def collect(read, call):
    source, name, period = read["source"], read["name"].strip(), read["window"]
    now = datetime.now().astimezone()
    if source == "current":
        session = await call("get_voice_context", topic="session", limit=1)
        world = await call("get_voice_context", topic="world", limit=1)
        if session.get("topic") != "session" or world.get("topic") != "world":
            raise ValueError("wrong topic")
        now = datetime.fromisoformat(world["observedAt"])
        room = _project(world.get("room") or {}, now)
        joined = room.pop("joinedAtAgo", None) if room.get("source") == "game_log" else None
        room.pop("joinedAtAgo", None)
        return {"currentWorld": room, "timeInCurrentLobby": joined,
                "timeOnlineAcrossAllLobbies": _elapsed(session.get("gameStartedAt"), now)}
    if source in LIVE:
        if source == "locate" and not name:
            return {"source": source, "missing": "friend name"}
        args = {"name": name} if source == "locate" else {}
        data = await call("get_voice_context", topic=source, limit=6, **args)
        if data.get("topic") != source:
            raise ValueError("wrong topic")
        now = datetime.fromisoformat(data["observedAt"])
        if now.tzinfo is None:
            raise ValueError("missing time zone")
    elif source == "avatars":
        data = await call("get_my_avatars", limit=6, **({"name": name} if name else {}))
    elif source in SOCIAL:
        args = {"utcOffsetMinutes": int(now.utcoffset().total_seconds() / 60)}
        if name and source in ("encounters", "companions", "invites"):
            args["user"] = name
        if period != "default":
            args["timeWindow"] = period
        data = await call("get_social_context", kind=source, limit=6, **args)
    else:
        raise ValueError("unsupported source")
    facts = _project(data, now)
    if source == "people" and (room := facts.get("room")):
        if room.get("source") != "game_log":
            room.pop("joinedAtAgo", None)
            facts["partialPresence"] = True
        else:
            facts["includingYou"] = facts["people"]["total"] + 1
    if source == "locate" and facts["friends"]["total"] > 1:
        facts = {"askWhichFriend": [row.get("displayName") for row in facts["friends"]["items"]]}
    return {"source": source, "data": facts}


def pack(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))
