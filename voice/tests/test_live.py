import unittest
from unittest.mock import AsyncMock

from vrcxd_voice.live import lookup


def page(*names, total=None, **fields):
    return {"items": [{"displayName": n, **fields} for n in names],
            "total": len(names) if total is None else total}


class LiveTests(unittest.IsolatedAsyncioTestCase):
    async def ask(self, intent, name="", **fields):
        self.call = AsyncMock(return_value={"topic": intent, **fields})
        return await lookup(intent, name, self.call)

    async def test_partial_is_not_an_empty_room(self):
        for rows in (page(), page("Sam")):
            answer = await self.ask("people", room={"source": "presence"}, people=rows)
            self.assertRegex(answer.text, "part|incomplete")

    async def test_world_is_named_only_when_known(self):
        self.assertIn("Moon", (await self.ask("world", room={"worldName": "Moon", "source": "game_log"})).text)
        self.assertNotIn("wrld_", (await self.ask("world", room={"worldName": "wrld_hidden:42"})).text)
        self.assertIn("don't see", (await self.ask("world")).text)

    async def test_prior_encounters_filter_is_applied_by_the_server(self):
        call = AsyncMock(return_value={"topic": "people", "room": {"source": "game_log", "joinedAt": "stamp"},
                                       "people": page("A", "B")})
        answer = await lookup("familiar", "", call)
        self.assertEqual(answer.people, ["A", "B"])
        self.assertEqual(answer.room, "stamp")
        call.assert_awaited_once_with("get_voice_context", topic="people", metBeforeOnly=True, limit=5)

    async def test_spoken_order_and_total_come_from_the_same_page(self):
        answer = await self.ask("online", friends=page("Sam", "Alex", "Kim", "Pat", total=240))
        self.assertIn("240 online", answer.text)
        self.assertIn("237 more", answer.text)
        self.assertEqual(answer.people, ["Sam", "Alex", "Kim"])
        self.assertNotIn("Pat", answer.text)

    async def test_lookup_never_discloses_private_location_or_id(self):
        answer = await self.ask("locate", "sam", friends=page("Sam", whereabouts="private",
                                worldName="Private", userId="usr_one", memo="secret"))
        self.assertEqual(answer.text, "Sam is in a private instance.")
        self.call.assert_awaited_once_with("get_voice_context", topic="locate", name="sam", limit=5)

    async def test_joinability_is_only_an_estimate(self):
        self.assertIn("may", (await self.ask("joinable", friends=page("Sam"))).text)
        self.assertIn("clearly", (await self.ask("joinable", friends=page())).text)

    async def test_ambiguous_and_missing_friends(self):
        answer = await self.ask("locate", "sam", friends=page("Sam A", "Sam B"))
        self.assertTrue(answer.ambiguous)
        self.assertEqual(answer.people, ["Sam A", "Sam B"])
        self.assertIn("couldn't match", (await self.ask("locate", "unknown", friends=page())).text)

    async def test_avatar_can_be_an_upload(self):
        answer = await self.ask("avatar", current={"name": "Ember", "isOwn": True})
        self.assertIn("Ember", answer.text)
        self.call.assert_awaited_once_with("get_my_avatars", limit=5)
        self.assertIn("don't know", (await self.ask("avatar")).text)
        self.assertIn("Pug", (await self.ask("avatars", avatars={"items": [{"name": "Pug"}], "total": 1})).text)

    async def test_invalid_data_never_becomes_no_friends(self):
        with self.assertRaises(ValueError):
            await self.ask("online", friends=page(total=1))
        with self.assertRaises(KeyError):
            await self.ask("people", room={"source": "game_log"})

    async def test_missing_names_and_identifiers_are_not_spoken(self):
        answer = await self.ask("online", friends=page(None, "usr_fake", "Alex", "https://example.test"))
        self.assertEqual(answer.people, ["Alex"])
        self.assertNotIn("usr_", answer.text)
