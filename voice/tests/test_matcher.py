import unittest

from vrcxd_voice.matcher import Ambiguous, Matched, Unmatched, match, normalize
from vrcxd_voice.protocol import Choice

CHOICES = [
    Choice(0, "Mute"),
    Choice(1, "Unmute"),
    Choice(2, "Open friend list"),
    Choice(3, "Åpne vennelisten"),
    Choice(4, "Don't disturb"),
    Choice(255, "Please wait"),
]


class MatcherTests(unittest.TestCase):
    def test_a_command_said_word_for_word(self):
        for said, id in {
            "Mute.": 0,
            " UNMUTE! ": 1,
            "Un-mute": 1,
            "Open friendlist": 2,
            "Hey, open friend list, please.": 2,
            "Vær så snill, åpne vennelisten": 3,
            "A\u030apne vennelisten": 3,
            "Dont disturb": 4,
            "Please wait.": 255,
        }.items():
            with self.subTest(said):
                self.assertEqual(match(said, CHOICES), Matched(id))

    def test_a_phrase_inside_a_sentence_is_not_the_command(self):
        for said in ("Do not mute", "ikke åpne vennelisten", "mute unmute", "apne vennelisten", "wait", "open the"):
            with self.subTest(said):
                self.assertEqual(match(said, CHOICES), Unmatched())

    def test_nothing_said_matches_nothing(self):
        # A phrase of symbols alone reads as nothing too, and must not match silence.
        for said in ("", "...", "please"):
            with self.subTest(said):
                self.assertEqual(match(said, [Choice(1, "★")]), Unmatched())

    def test_choices_that_read_the_same_are_ambiguous(self):
        self.assertEqual(match("go home", [Choice(1, "Go home"), Choice(2, "go home!")]), Ambiguous())

    def test_the_closest_form_wins(self):
        self.assertEqual(match("now here", [Choice(1, "nowhere"), Choice(2, "now here")]), Matched(2))

    def test_other_scripts_keep_their_marks(self):
        self.assertEqual(normalize("नमस्ते!"), "नमस्ते")
