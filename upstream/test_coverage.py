"""Tests of coverage.py, run in CI by repo.yml: python -I -m unittest discover -s upstream -t upstream

They use upstream numbers far above any real one (900001...), so the repository's own test tags
never match them, and point the ledger's files at a temporary folder.
"""

import importlib.util
import io
import json
import sys
import tempfile
import unittest
import unittest.mock
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

spec = importlib.util.spec_from_file_location("ledger", Path(__file__).resolve().parent / "coverage.py")
ledger = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ledger)


def gh_line(number, title="A title", body=None, state_reason="completed", merged=None):
    """One line as fetch() prints it; merged is None for an issue, else whether the PR merged."""
    pr = None if merged is None else {"merged_at": "2026-12-01T00:00:00Z" if merged else None}
    return json.dumps({"number": number, "title": title, "body": body,
                       "state_reason": None if merged is not None else state_reason, "pr": pr})


class LedgerFiles(unittest.TestCase):
    """Points ITEMS, BASELINE and LEDGER at a temporary folder for each test."""

    def setUp(self):
        self.dir = Path(tempfile.mkdtemp())
        self.saved = (ledger.ITEMS, ledger.BASELINE, ledger.LEDGER, ledger.fetch)
        ledger.ITEMS = self.dir / "items.json"
        ledger.BASELINE = self.dir / "untriaged.txt"
        ledger.LEDGER = self.dir / "not-applicable.json"
        self.write_ledger([])

    def tearDown(self):
        ledger.ITEMS, ledger.BASELINE, ledger.LEDGER, ledger.fetch = self.saved

    def write_ledger(self, items):
        ledger.LEDGER.write_text(json.dumps({
            "parts": ["server", "client", "agent", "none"],
            "kinds": {"packaging": "the original's packaging"},
            "items": items,
        }), encoding="utf-8")

    def write_items(self, *lines):
        ledger.ITEMS.write_text(json.dumps(ledger.parse_items("\n".join(lines))), encoding="utf-8")

    def run_main(self, *args):
        argv, sys.argv = sys.argv, ["coverage.py", *args]
        out = io.StringIO()
        try:
            with redirect_stdout(out):
                code = ledger.main()
        finally:
            sys.argv = argv
        return code, out.getvalue()


class TagChecks(LedgerFiles):
    def test_check_rejects_both_swapped_server_attributes_but_allows_open_numbers(self):
        self.write_items(gh_line(900001), gh_line(900002, merged=True))
        root = Path(self.dir)
        source = root / "server" / "Common.Tests" / "Regression.cs"
        source.parent.mkdir(parents=True)
        with unittest.mock.patch.multiple(ledger, ROOT=root, SERVER=root / "server"):
            source.write_text("[Test, Regressions.Pr(900001), Issue(900002), Issue(900003)]")
            errors = io.StringIO()
            with redirect_stderr(errors):
                code, _ = self.run_main("--check")
            report = errors.getvalue()
            self.assertEqual(code, 1)
            self.assertIn("#900001 has type issue, tagged Pr", report)
            self.assertIn("#900002 has type pr, tagged Issue", report)
            source.write_text("[Test, Issue(900001), Pr(900002), Issue(900003)]")
            self.assertEqual(self.run_main("--check")[0], 0)

    def test_test_evidence_excludes_closed_without_change_even_when_tagged(self):
        items = ledger.parse_items("\n".join([gh_line(1), gh_line(2, merged=True), gh_line(3, merged=False)]))
        tags = {1: ["client file"], 3: ["server file"]}
        state = ledger.classify(items, tags, {2: "packaging"})
        for markdown in (True, False):
            report = ledger.summary(items, state, tags, markdown)
            self.assertIn("1/2 (50.0%)", report)
            self.assertIn("2/2", report)
            self.assertIn("server 0, client 1", report)


class ParseItems(unittest.TestCase):
    def test_issues_keep_how_upstream_closed_them_and_prs_whether_they_merged(self):
        items = ledger.parse_items("\n".join([
            gh_line(900004, merged=False),
            gh_line(900001),
            gh_line(900002, state_reason="not_planned"),
            gh_line(900003, merged=True),
            gh_line(900005, state_reason=None),
        ]))
        self.assertEqual([(i["number"], i["kind"], i["outcome"]) for i in items], [
            (900001, "issue", "completed"),
            (900002, "issue", "not_planned"),
            (900003, "pr", "merged"),
            (900004, "pr", "unmerged"),
            (900005, "issue", "completed"),
        ])

    def test_a_pr_records_the_items_its_body_says_it_fixes(self):
        body = "Fixes #900001, closes https://github.com/vrcx-team/VRCX/issues/900002\nresolved: #900003 and #900009 is only mentioned"
        (pr,) = ledger.parse_items(gh_line(900010, body=body, merged=True))
        self.assertEqual(pr["fixes"], [900001, 900002, 900003])

    def test_titles_lose_their_line_breaks_and_extra_spaces(self):
        (item,) = ledger.parse_items(gh_line(900001, title="  Two\nlines   here "))
        self.assertEqual(item["title"], "Two lines here")


class Refresh(LedgerFiles):
    def test_refresh_rewrites_the_items_and_names_only_the_new_ones(self):
        self.write_items(gh_line(900001))
        with redirect_stdout(io.StringIO()):
            new = ledger.refresh("\n".join([gh_line(900001), gh_line(900002), gh_line(900003, merged=True)]))
        self.assertEqual(new, {900002, 900003})
        self.assertEqual([i["number"] for i in ledger.load_items()], [900001, 900002, 900003])

    def test_add_new_lists_only_new_items_nobody_has_accounted_for(self):
        baseline = {900001}
        new = {900002, 900003}
        untriaged = {900001, 900002, 900004}  # 900003 is tested; 900004 is old and lost its tag
        self.assertEqual(ledger.add_new(baseline, new, untriaged), {900001, 900002})

    def test_refresh_add_new_puts_new_untriaged_items_on_the_list_and_never_on_not_applicable(self):
        self.write_items(gh_line(900001))
        ledger.write_baseline({900001}, {i["number"]: i for i in ledger.load_items()})
        ledger.fetch = lambda: "\n".join([
            gh_line(900001),
            gh_line(900002, title="Newly closed bug"),
            gh_line(900003, state_reason="not_planned"),  # upstream changed nothing: not listed
            gh_line(900004, merged=False),                # never merged: not listed
        ])

        code, out = self.run_main("--refresh", "--add-new", "--check")

        self.assertEqual(code, 0, out)
        self.assertEqual(ledger.load_baseline(), {900001, 900002})
        self.assertIn("#900002 issue Newly closed bug", ledger.BASELINE.read_text(encoding="utf-8"))
        self.assertEqual(json.loads(ledger.LEDGER.read_text(encoding="utf-8"))["items"], [])

    def test_without_add_new_a_newly_closed_item_fails_the_check(self):
        self.write_items(gh_line(900001))
        ledger.write_baseline({900001}, {i["number"]: i for i in ledger.load_items()})
        ledger.fetch = lambda: "\n".join([gh_line(900001), gh_line(900002)])
        with redirect_stdout(io.StringIO()), unittest.mock.patch("sys.stderr", io.StringIO()):
            code, _ = self.run_main("--refresh", "--check")
        self.assertEqual(code, 1)
        self.assertEqual(ledger.load_baseline(), {900001})

    def test_add_new_needs_refresh(self):
        with redirect_stdout(io.StringIO()), unittest.mock.patch("sys.stderr", io.StringIO()), self.assertRaises(SystemExit):
            self.run_main("--add-new")

    def test_an_item_upstream_reopened_leaves_the_list(self):
        self.write_items(gh_line(900001), gh_line(900002))
        ledger.write_baseline({900001, 900002}, {i["number"]: i for i in ledger.load_items()})
        ledger.fetch = lambda: gh_line(900001)  # 900002 was reopened
        code, out = self.run_main("--refresh", "--add-new", "--check")
        self.assertEqual(code, 0, out)
        self.assertEqual(ledger.load_baseline(), {900001})


class Check(LedgerFiles):
    def test_an_item_on_the_list_that_is_now_accounted_for_fails_until_shrunk(self):
        self.write_items(gh_line(900001), gh_line(900002))
        ledger.write_baseline({900001, 900002}, {i["number"]: i for i in ledger.load_items()})
        self.write_ledger([{"number": 900002, "part": "none", "kind": "packaging", "note": "the installer"}])
        with unittest.mock.patch("sys.stderr", io.StringIO()):
            self.assertEqual(self.run_main("--check")[0], 1)
        self.assertEqual(self.run_main("--shrink", "--check")[0], 0)
        self.assertEqual(ledger.load_baseline(), {900001})

    def test_a_malformed_not_applicable_entry_fails_the_check(self):
        self.write_items(gh_line(900001), gh_line(900002))
        ledger.write_baseline(set(), {})
        self.write_ledger([
            {"number": 900002, "part": "desktop", "kind": "packaging", "note": "a part that is not one"},
            {"number": 900001, "part": "none", "kind": "packaging", "note": " "},
        ])
        _, problems = ledger.not_applicable()
        self.assertEqual(len(problems), 3, problems)  # unsorted, the unknown part, the empty note

    def test_a_merged_pr_and_the_issue_it_fixes_count_as_one_fix(self):
        items = ledger.parse_items("\n".join([gh_line(900001), gh_line(900002, body="Fixes #900001", merged=True)]))
        state = ledger.classify(items, {900002: ["client x.test.ts:1"]}, {})
        self.assertEqual(state, {900001: "linked", 900002: "tested"})


if __name__ == "__main__":
    unittest.main()
