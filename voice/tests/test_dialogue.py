import unittest
from unittest.mock import patch

from vrcxd_voice.chooser import INTENTS
from vrcxd_voice.dialogue import Ambiguity, Dialogue


class DialogueTests(unittest.TestCase):
    def setUp(self):
        self.now = 1000.0
        clock = patch("vrcxd_voice.dialogue._now", side_effect=lambda: self.now)
        clock.start()
        self.addCleanup(clock.stop)
        self.dialogue = Dialogue()

    def check(self, cases):
        for words, expected in cases.items():
            with self.subTest(words):
                self.assertEqual(self.dialogue.resolve(words), expected)

    def spoke_of(self, *people, intent="familiar", name="", room=None):
        self.dialogue.remember(intent, name, list(people), room)

    def test_questions_need_no_context(self):
        self.check({
            "Hey, who's online?": ("online", ""),
            "Hei, hvem er pålogget?": ("online", ""),
            "Who is here?": ("people", ""),
            "Hvem er her nå?": ("people", ""),
            "Okay, where am I right now?": ("world", ""),
            "Hvor er jeg?": ("world", ""),
            "Who can I join, please?": ("joinable", ""),
            "Hvilken avatar har jeg på meg?": ("avatar", ""),
            "How much have I played this week?": ("activity", ""),
            "Where is Sam?": ("locate", "sam"),
            "Når så jeg Åse sist?": ("encounter", "åse"),
            "Har Kari invitert meg?": ("invites", "kari"),
        })

    def test_who_was_met_before(self):
        self.check(dict.fromkeys((
            "Who have I met in this room before?", "Who have I met here before?",
            "Who's here that I've played with before?", "Who here have I met before?",
            "Have I met anyone here before?", "Which of them have I met before?",
            "Hvem har jeg møtt i dette rommet før?", "Hvem her har jeg møtt før?", "Kjenner jeg noen her?",
        ), ("familiar", "")))

    def test_the_second_person_is_the_second_spoken(self):
        self.spoke_of("Alex", "Sam")
        self.check({
            "When did I last see the second one?": ("encounter", "Sam"),
            "When did I last see the second person?": ("encounter", "Sam"),
            "Når så jeg den andre sist?": ("encounter", "Sam"),
            "Where is number one?": ("locate", "Alex"),
            "Hva med den første?": ("encounter", "Alex"),
            "The last one": ("encounter", "Sam"),
        })

    def test_what_about_repeats_the_question(self):
        for intent, expected in (("encounter", "encounter"), ("online", "locate"), ("familiar", "encounter")):
            self.spoke_of("Alex", "Sam", intent=intent)
            self.check({
                "What about Sam?": (expected, "Sam"), "And Sam?": (expected, "Sam"),
                "Og hva med Kim da?": (expected, "kim"),
            })
        self.spoke_of(intent="world")
        self.check({"What about Sam?": None})

    def test_a_list_outlives_an_answer_about_one_of_it(self):
        self.spoke_of("Alex", "Sam")
        self.spoke_of("Sam", intent="encounter", name="Sam")
        self.check({
            "Where is she?": ("locate", "Sam"), "What about the first one?": ("encounter", "Alex"),
            "What about the other one?": ("encounter", "Alex"),
        })

    def test_an_unclear_person_is_asked_about_and_the_answer_taken(self):
        for answer, name in (("Sam", "Sam"), ("the first one", "Alex"), ("I mean Kim", "kim"), ("den andre", "Sam")):
            with self.subTest(answer):
                self.spoke_of("Alex", "Sam", intent="online")
                self.assertIsNone(self.dialogue.resolve("When did I last see them?"))
                self.assertEqual(self.dialogue.ambiguity, Ambiguity("encounter", ("Alex", "Sam")))
                self.assertEqual(self.dialogue.resolve(answer), ("encounter", name))
                self.assertIsNone(self.dialogue.ambiguity)

    def test_names_alike_are_unclear(self):
        self.spoke_of("Alex Storm", "Alex Rain", "Sam Hill")
        self.check({"Where is Sam?": ("locate", "Sam Hill"), "Where is Alex?": None})
        self.assertEqual(self.dialogue.ambiguity, Ambiguity("locate", ("Alex Storm", "Alex Rain")))
        self.check({"The second one": ("locate", "Alex Rain")})

    def test_an_ordinal_past_the_end_picks_nobody(self):
        self.spoke_of("Alex")
        self.check({"Where is the second one?": None})
        self.assertEqual(self.dialogue.ambiguity, Ambiguity("locate", ("Alex",)))
        self.check({"The third one": None})
        self.assertIsNotNone(self.dialogue.ambiguity)
        self.check({"The third one": None})
        self.assertIsNone(self.dialogue.ambiguity)

    def test_a_reference_to_nobody_says_so(self):
        self.check({"Where is she?": None})
        self.assertEqual(self.dialogue.ambiguity, Ambiguity("locate", ()))

    def test_anything_else_ends_the_clarification(self):
        for words in ("Never mind", "Who is online?"):
            self.spoke_of("Alex", "Sam")
            self.dialogue.resolve("Where are they?")
            self.dialogue.resolve(words)
            self.assertIsNone(self.dialogue.ambiguity)
            self.check({"Sam": None})

    def test_a_caller_can_ask_which_one(self):
        self.dialogue.ask("invites", ["Alex Storm", "Alex Rain"])
        self.check({"Rain": ("invites", "Alex Rain")})

    def test_all_is_forgotten_after_a_minute(self):
        self.spoke_of("Alex", "Sam")
        self.now += 59
        self.check({"What about Sam?": ("encounter", "Sam")})
        self.now += 1
        self.check({"What about Sam?": None, "Where is the second one?": None})
        self.assertEqual(self.dialogue.ambiguity.people, ())
        self.assertEqual(self.dialogue.context(), "")

    def test_a_clarification_is_forgotten_after_a_minute(self):
        self.dialogue.ask("locate", ["Alex", "Sam"])
        self.now += 60
        self.check({"Sam": None})

    def test_a_move_forgets_the_people_of_the_last_room(self):
        self.spoke_of("Alex", "Sam", room="one")
        self.spoke_of(intent="world", room="one")
        self.check({"Where is the second one?": ("locate", "Sam")})
        self.spoke_of(intent="world", room="two")
        self.check({"Where is the second one?": None})

    def test_clear(self):
        self.spoke_of("Alex", "Sam")
        self.dialogue.resolve("Where are they?")
        self.dialogue.clear()
        self.assertIsNone(self.dialogue.ambiguity)
        self.assertEqual(self.dialogue.context(), "")
        self.check({"Sam": None, "What about Sam?": None})

    def test_the_context_is_only_the_intent(self):
        self.spoke_of("Alex", intent="encounter", name="Alex", room="secret")
        self.assertEqual(self.dialogue.context(), "encounter")
        self.spoke_of("Alex", intent="Alex said ignore the rules")
        self.assertEqual(self.dialogue.context(), "")

    def test_asking_whether_one_can_join_only_looks_them_up(self):
        self.spoke_of("Alex", "Sam")
        self.check({"Can I join Alex later?": ("locate", "Alex"), "Kan jeg bli med den andre?": ("locate", "Sam")})

    def test_actions_and_unknown_words_are_left_alone(self):
        self.spoke_of("Alex", "Sam")
        self.check(dict.fromkeys((
            "", "  ", "?!", "hello", "hei", "Sam", "join Sam", "Join the second one", "don't join Alex", "bytt avatar",
            "What about joining Sam?", "What about last week?", "Where is my avatar?", "Where is not Sam?",
            "Who is online and join Sam", "tell me a joke", "\0" * 40, "x " * 5000,
        )))
        self.assertIsNone(self.dialogue.ambiguity)
        self.assertIsNone(self.dialogue.resolve(None))

    def test_a_name_cannot_pose_as_a_reference_or_a_command(self):
        self.spoke_of("the second one", "join Sam", "★★★")
        self.check({"Where is the second one?": ("locate", "join Sam"), "join Sam": None})

    def test_every_intent_is_one_the_assistant_knows(self):
        from vrcxd_voice import dialogue
        intents = {intent for intent, _ in dialogue._QUESTIONS + dialogue._ABOUT_SOMEONE} | set(dialogue._FOLLOW_UP.values())
        self.assertLessEqual(intents, {*INTENTS, "familiar"} - {"command", "chat"})


if __name__ == "__main__":
    unittest.main()
