import unittest
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock

from vrcxd_voice.assistant import Assistant
from vrcxd_voice.controls import PREFACE, catalogue_names, explicit, mentions, spelled
from vrcxd_voice.matcher import normalize
from vrcxd_voice.mcp import CONTROLS_TOOL, Unavailable

AVATAR = {"name": "Cloud", "toggleLabels": ["jacket", "t pose"], "switchEnabled": True}
# As the server's tool answers, with the raw key. Only names may be used, and only here.
LIVE = {"controls": {"total": 3, "items": [
    {"name": "Hair Style", "kind": "int", "value": 1, "aliases": ["haircut"], "key": "VF9_Hair/Secret"},
    {"name": "Glow", "kind": "float", "value": 0.5, "aliases": []},
    {"name": "Hats & More", "kind": "bool", "value": False, "aliases": None, "menu": "Main › Clothes"}]}}


def words(transcript):
    return PREFACE.sub("", normalize(transcript))


def service(transcript, live=None, **answers):
    async def infer(endpoint, body, deadline):
        return {"rehearse": {"transcript": transcript}, "route": {"reads": []}, "answer": {"text": "Sure."}}[endpoint]

    return SimpleNamespace(
        infer=AsyncMock(side_effect=infer), dialogue=AsyncMock(return_value="independent"), research=None,
        auto_research=False, mcp=Mock(call=AsyncMock(**(answers or {"return_value": live or LIVE}))))


class ExplicitTests(unittest.TestCase):
    def test_requests_that_need_no_catalogue(self):
        for phrase in (
            "Jacket off.", "My jacket on, please", "hair bow off", "Take off jacket", "Take off my jacket.",
            "Hey Claude, could you take my jacket off?", "take that hat off", "Put my hood back on", "Put the hood up on",
            "Set hair to 3", "Set hair style to two", "Set the glow to fifty percent", "Turn the glow up to half",
            "Dim lights to twenty five percent", "Glow to fifty percent", "Set glow to max", "Glow to 1.5%",
            "Undo", "Undo that", "Switch back", "Can you switch back please", "Change it back", "Put it back",
            "Turn it back on", "Revert that", "Go back to my previous avatar",
        ):
            with self.subTest(phrase):
                self.assertTrue(explicit(words(phrase), phrase))

    def test_questions_and_conversation_stay_with_the_assistant(self):
        for phrase in (
            "Is my jacket on?", "Is my jacket on", "What does the jacket look like with the hood off", "Jacket on?",
            "How do I take off my jacket?", "Should I take my jacket off", "Did it go to 50%?", "Who's on",
            "Anyone on", "Which friends are on", "What's going on", "I have the day off", "Hold on", "Come on", "Go on",
            "Carry on", "Take the day off", "Take off", "Take off for Tokyo", "Don't take off my jacket",
            "Jacket not off", "I went from ten to fifty percent", "Prices went up to 50%", "Set the scene to a pirate ship",
            "Tell me about avatars", "Jacket", "Hair three", "Remove the jacket", "Show me who is online",
        ):
            with self.subTest(phrase):
                self.assertFalse(explicit(words(phrase), phrase))


class NameTests(unittest.TestCase):
    def test_the_catalogue_is_reduced_to_names_and_aliases(self):
        self.assertEqual(catalogue_names(LIVE), {("hairstyle", "int"), ("haircut", "int"), ("glow", "float"),
                                                 ("hatsmore", "bool"), ("clotheshatsmore", "bool")})
        self.assertEqual(catalogue_names({"controls": LIVE["controls"]["items"]}), catalogue_names(LIVE))
        for bad in ({}, {"controls": None}, {"controls": {"items": "x"}}, {"controls": ["x", {"name": "x"}, {"name": 3, "kind": "int"}]}):
            self.assertEqual(catalogue_names(bad), frozenset())

    def test_named_controls_in_the_ways_people_say_them(self):
        for phrase, name, kind in (
            ("Jacket.", "jacket", "bool"), ("The jacket", "jacket", "bool"), ("Hide my wings", "wings", "bool"),
            ("Remove the hat", "hat", "bool"), ("Flip the hat", "hat", "bool"), ("My hat", "my hat", "bool"),
            ("Could you hide the wings?", "wings", "bool"), ("T-pose", "TPose", "bool"),
            ("Jacket two", "Jacket 2", "bool"), ("Hats and more", "Hats & More", "bool"),
            ("Hairstyle 2", "hair style", "int"), ("Hair style two", "hair style", "int"),
            ("hair style option three", "hair style", "int"), ("Hair to 3", "hair", "int"), ("Hair to", "hair", "int"),
            ("Pick hair 3", "hair", "int"), ("Set outfit to casual", "outfit", "int"), ("Glow 50%", "glow", "float"),
            ("Glow fifty percent", "glow", "float"), ("glow max", "glow", "float"), ("Glow up to half", "glow", "float"),
        ):
            with self.subTest(phrase):
                self.assertTrue(mentions(words(phrase), phrase) & spelled([name], kind))

    def test_a_kind_that_cannot_take_the_wording_is_no_match(self):
        for phrase, name, kind in (("Glow", "glow", "float"), ("Hair", "hair", "int"), ("Jacket 3", "jacket", "bool"),
                                   ("Glow to", "glow", "float")):
            with self.subTest(phrase):
                self.assertFalse(mentions(words(phrase), phrase) & spelled([name], kind))

    def test_questions_replies_and_longer_sentences_name_nothing(self):
        for phrase, label in (("Jacket?", "jacket"), ("Yes.", "yes"), ("Okay, thanks", "thanks"), ("Continue", "continue"),
                              ("What is a jacket", "jacket"), ("I like the jacket", "jacket"),
                              ("Not the jacket", "jacket"), ("Tell me about jackets", "jackets")):
            with self.subTest(phrase):
                self.assertFalse(mentions(words(phrase), phrase) & spelled([label]))


class RoutingTests(unittest.IsolatedAsyncioTestCase):
    async def test_a_name_in_the_snapshot_needs_no_lookup_and_no_model(self):
        services = service("Jacket.")
        self.assertEqual(await Assistant(services).turn({"liveAvatar": AVATAR}, True), {"transcript": "Jacket."})
        services.mcp.call.assert_not_awaited()
        services.dialogue.assert_not_awaited()
        services.infer.assert_awaited_once()

    async def test_sliders_selectors_and_own_names_come_from_the_live_catalogue(self):
        for phrase in ("Hair style three", "Haircut 2", "Glow fifty percent"):
            services = service(phrase)
            self.assertEqual(await Assistant(services).turn({"liveAvatar": AVATAR}, False), {"transcript": phrase})
            self.assertEqual(services.mcp.call.await_args.args, (CONTROLS_TOOL,))
            self.assertNotIn("account", services.mcp.call.await_args.kwargs)
            services.dialogue.assert_not_awaited()

    async def test_a_name_on_a_later_page_is_found_and_paging_ends(self):
        first = {"controls": {"items": [{"name": "Boots", "kind": "bool"}], "truncated": True, "nextOffset": 200}}
        services = service("Haircut 2", side_effect=[first, LIVE])
        self.assertEqual(await Assistant(services).turn({"liveAvatar": AVATAR}, False), {"transcript": "Haircut 2"})
        self.assertEqual([c.kwargs["offset"] for c in services.mcp.call.await_args_list], [0, 200])
        services = service("Haircut 2", return_value=first)
        self.assertEqual((await Assistant(services).turn({"liveAvatar": AVATAR}, False))["text"], "Sure.")
        self.assertEqual(services.mcp.call.await_count, 2)

    async def test_unknown_names_and_failed_lookups_remain_conversation_without_the_catalogue(self):
        for answers in ({"return_value": LIVE}, {"side_effect": Unavailable()}, {"side_effect": OSError()}):
            services = service("Banana", **answers)
            result = await Assistant(services).turn({"liveAvatar": AVATAR}, False)
            self.assertEqual(result["text"], "Sure.")
            sent = str([call.args[1] for call in services.infer.await_args_list])
            for private in ("Hair", "Secret", "haircut"):
                self.assertNotIn(private, sent)

    async def test_without_a_shared_avatar_nothing_is_looked_up(self):
        services = service("Glow 50")
        self.assertIn("text", await Assistant(services).turn({}, False))
        services.mcp.call.assert_not_awaited()

    async def test_a_followup_keeps_a_bare_name_in_the_conversation(self):
        services = service("Jacket.")
        result = await Assistant(services).turn({"liveAvatar": AVATAR, "continuation": True}, False)
        self.assertEqual(result["text"], "Sure.")
        services.mcp.call.assert_not_awaited()
        # The PC refuses this one itself and says to use the trigger.
        services = service("Jacket off.")
        self.assertEqual(await Assistant(services).turn({"continuation": True}, False), {"transcript": "Jacket off."})

    async def test_a_scene_never_turns_into_a_request(self):
        services = service("Jacket off.")
        services.dialogue.return_value = "fiction"
        assistant = Assistant(services)
        assistant.scene = ("A play", "", float("inf"))
        self.assertIn("text", await assistant.turn({"liveAvatar": AVATAR}, False))
        services.mcp.call.assert_not_awaited()


if __name__ == "__main__":
    unittest.main()
