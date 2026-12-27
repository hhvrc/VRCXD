import unittest
from datetime import UTC, datetime, timedelta
from unittest.mock import patch

from vrcxd_voice.history import KINDS, lookup

NOW = datetime(2026, 3, 10, 12, tzinfo=UTC)
MINUTE = 60_000
HOUR = 60 * MINUTE


def ago(**elapsed):
    # .NET writes seven fractional digits.
    return (NOW - timedelta(**elapsed)).strftime("%Y-%m-%dT%H:%M:%S.0000000+00:00")


def seen(name, friend=True, world="The Black Cat", **elapsed):
    worlds = [{"worldId": "wrld_1", "worldName": world, "lastSeenThere": ago(**elapsed)}] if world else []
    return {"userId": "usr_1", "displayName": name, "isFriend": friend, "lastSeen": ago(**elapsed), "worlds": worlds}


def fading(name, time, previous, **elapsed):
    return {"userId": "usr_1", "displayName": name, "timeMs": time, "previousTimeMs": previous, "lastSeenTogether": ago(**elapsed)}


def invites(name, received, requests=0, sent=0):
    return {
        "userId": "usr_1", "displayName": name, "isFriend": True, "invitesReceived": received,
        "inviteRequestsReceived": requests, "invitesSent": sent, "inviteRequestsSent": 0,
    }


def together(name, time=HOUR):
    return {"userId": "usr_1", "displayName": name, "timeMs": time}


class HistoryTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        clock = patch("vrcxd_voice.history._now", return_value=NOW)
        clock.start()
        self.addCleanup(clock.stop)

    async def ask(self, intent, name="", data=None, **result):
        self.calls = []

        async def call(tool, arguments):
            self.calls.append((tool, arguments))
            return {"account": {"id": "usr_me"}, "result": result} if data is None else data

        answer = await lookup(intent, name, call)
        for tool, arguments in self.calls:
            self.assertIn(tool, KINDS)
            self.assertNotIn("account", arguments)
        if answer is not None:
            self.assertLessEqual(len(answer), 220)
            self.assertNotRegex(answer, "(usr|wrld)_")
        return answer

    async def test_last_meeting_with_someone(self):
        answer = await self.ask("encounter", " Alice ", rows=[seen("Alice", days=3)])
        self.assertEqual(answer, "You last met Alice 3 days ago in The Black Cat.")
        self.assertEqual(self.calls, [("encounters", {"user": "Alice", "limit": 200})])

    async def test_last_friend_met_skips_strangers(self):
        answer = await self.ask("encounter", rows=[seen("Stranger", friend=False, hours=1), seen("Bob", hours=2), seen("Alice", days=1)])
        self.assertEqual(answer, "The last friend you met was Bob, 2 hours ago in The Black Cat.")
        self.assertEqual(self.calls, [("encounters", {"timeWindow": "all", "audience": "friends", "limit": 1})])

    async def test_nobody_met(self):
        self.assertEqual(await self.ask("encounter", "Zed", rows=[]), "I have no record of you meeting Zed.")
        self.assertIn("no friends", await self.ask("encounter", rows=[seen("Stranger", friend=False, days=1)]))

    async def test_partial_name_prefers_exact_then_the_only_friend(self):
        rows = [seen("Alicia", days=1), seen("Ali", days=2)]
        self.assertIn("met Ali 2 days", await self.ask("encounter", "ali", rows=rows))
        rows = [seen("Alicia", friend=False, days=1), seen("Alice", days=2)]
        self.assertIn("met Alice 2 days", await self.ask("encounter", "ali", rows=rows))
        rows = [seen("Alicia", days=1), seen("Alice", days=2)]
        self.assertEqual(await self.ask("encounter", "ali", rows=rows), "Several people match, such as Alicia and Alice. Which one?")

    async def test_how_long_ago(self):
        for elapsed, spoken in (
            ({"minutes": 1}, "just now"), ({"minutes": 59}, "59 minutes ago"), ({"minutes": 61}, "1 hour ago"),
            ({"days": 2}, "2 days ago"), ({"days": 14}, "2 weeks ago"), ({"days": 70}, "2 months ago"), ({"days": 800}, "2 years ago"),
        ):
            with self.subTest(elapsed):
                self.assertEqual(await self.ask("encounter", "Al", rows=[seen("Al", world=None, **elapsed)]), f"You last met Al {spoken}.")

    async def test_week_of_playtime(self):
        totals = {"playtimeMs": 265 * MINUTE, "sessions": 4, "activeDays": 4}
        answer = await self.ask("activity", totals=totals, topWorlds=[{"worldId": "wrld_1", "worldName": "Hall"}])
        self.assertEqual(answer, "In the last 7 days you played for 4 hours and 25 minutes on 4 days. Your top world was Hall.")
        self.assertEqual(self.calls, [("activity", {"timeWindow": "7d", "limit": 1})])
        self.assertIn("no playtime", await self.ask("activity", totals={"playtimeMs": 0, "activeDays": 0}, topWorlds=[]))

    async def test_who_the_account_is_with_most(self):
        answer = await self.ask("companions", rows=[together("Alice", 20 * HOUR), together("Bob"), together("Cy")])
        self.assertEqual(answer, "In the last 30 days you spent the most time with Alice, 20 hours. Next: Bob and Cy.")
        self.assertEqual(self.calls, [("copresence", {"timeWindow": "30d", "audience": "friends", "limit": 3})])
        self.assertIn("no time with friends", await self.ask("companions", rows=[]))

    async def test_who_someone_else_is_with_most(self):
        answer = await self.ask("companions", "alice", displayName="Alice", rows=[together("Bob"), together("Cy")])
        self.assertEqual(answer, "Alice is most often seen with Bob and Cy.")
        self.assertEqual(self.calls, [("companions", {"user": "alice", "limit": 3})])
        self.assertIn("anyone else with Alice", await self.ask("companions", "alice", displayName="Alice", rows=[]))

    async def test_unclear_name(self):
        data = {"needsDisambiguation": {"query": "kim", "candidates": [
            {"userId": "usr_a", "displayName": "Kim A"}, {"userId": "usr_b", "displayName": "Kim B"},
        ]}}
        self.assertEqual(await self.ask("companions", "kim", data), "Several people match, such as Kim A and Kim B. Which one?")

    async def test_fading_friends(self):
        answer = await self.ask("fading", rows=[
            fading("Alice", HOUR, 9 * HOUR, days=2), fading("Bob", 0, 2 * HOUR, days=35), fading("Cy", 0, HOUR, days=40),
        ])
        self.assertEqual(answer, "You haven't met Bob or Cy in the last 30 days. Bob was last seen 5 weeks ago.")
        self.assertEqual(self.calls, [("fading", {"timeWindow": "30d", "limit": 200})])
        answer = await self.ask("fading", rows=[fading("Alice", HOUR, 9 * HOUR, days=2)])
        self.assertEqual(answer, "You've seen less of Alice: 1 hour in the last 30 days, down from 9 hours.")
        self.assertIn("No friends", await self.ask("fading", rows=[]))

    async def test_fading_with_a_name_is_when_they_were_last_met(self):
        self.assertEqual(await self.ask("fading", "Bob", rows=[seen("Bob", world=None, days=35)]), "You last met Bob 5 weeks ago.")

    async def test_invites(self):
        rows = [invites("Alice", 1, sent=9), invites("Bob", 4), invites("Cy", 0, requests=3)]
        answer = await self.ask("invites", rows=rows)
        self.assertEqual(answer, "In the last 30 days, Bob invited you the most, 4 times. Next: Alice.")
        self.assertEqual(self.calls, [("invites", {"timeWindow": "30d", "limit": 200})])
        answer = await self.ask("invites", "cy", rows=rows)
        self.assertEqual(answer, "In the last 30 days, Cy sent you 0 invites and 3 invite requests.")
        self.assertIn("no invites from Zed", await self.ask("invites", "Zed", rows=rows))
        self.assertIn("no invites to you", await self.ask("invites", rows=[]))

    async def test_ids_and_long_names_are_not_spoken(self):
        answer = await self.ask("encounter", "x", rows=[seen("usr_0a1b-22", world="wrld_0a1b-22", days=3)])
        self.assertEqual(answer, "You last met someone 3 days ago.")
        long = "Very long name " * 20
        await self.ask("fading", rows=[fading(long, 0, HOUR, days=35)] * 3)
        await self.ask("companions", rows=[together(long)] * 3)
        await self.ask("encounter", long, rows=[])

    async def test_unknown_intent_calls_nothing(self):
        self.assertIsNone(await self.ask("delete", "Alice"))
        self.assertEqual(self.calls, [])

    async def test_result_that_is_not_understood(self):
        for data in ([], "error", {}, {"result": None}, {"result": {}}, {"result": {"rows": [1]}}, {"result": {"rows": [{}]}}):
            for intent in ("encounter", "activity", "companions", "fading", "invites"):
                with self.subTest(data=data, intent=intent):
                    if intent == "encounter" and data == {"result": {"rows": [{}]}}:
                        continue  # A row without isFriend is simply not a friend.
                    self.assertIsNone(await self.ask(intent, data=data))

    async def test_tool_error_reaches_the_caller(self):
        async def call(tool, arguments):
            raise RuntimeError("no such user")

        with self.assertRaises(RuntimeError):
            await lookup("companions", "Zed", call)
