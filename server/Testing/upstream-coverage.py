"""The ledger of closed vrcx-team/VRCX issues and PRs: which are tested, which do not apply, which
upstream closed without a change, and which nobody has looked at yet.

Usage (Python 3.11+, no packages; --refresh also needs the gh CLI):
    python -I server/Testing/upstream-coverage.py                 # the coverage numbers
    python -I server/Testing/upstream-coverage.py --todo 20 --grep friend
    python -I server/Testing/upstream-coverage.py --item 1979     # where one item is accounted for
    python -I server/Testing/upstream-coverage.py --check         # CI: the untriaged list only shrinks
    python -I server/Testing/upstream-coverage.py --shrink        # drop items that are now accounted for
    python -I server/Testing/upstream-coverage.py --refresh       # re-read upstream's closed items

Every closed upstream item lives in upstream-items.json (number, kind, how upstream closed it, its
title and the items it says it fixes), so the ledger runs from the repo alone, in CI too. An item
is accounted for when it is

  - tested: a tag in a test, by the conventions in server/Testing/README.md:
      server: [Issue(n)] / [Pr(n)] attributes under server/*Tests*/;
      web client: a vitest or Playwright describe/test/it title starting "upstream #n" under
        client/src/ or client/e2e/;
      agent: a Rust test function named upstream_<n>_... under agent/src/ or agent/tests/;
  - tested through a link: a merged PR whose body says it fixes an issue, where one of the two is
    tested (the PR's fix is the issue's fix, so one test pins both);
  - not applicable: an entry in server/API.IntegrationTests/Regressions/NotApplicable.cs;
  - closed without a change: an issue closed as not planned or a duplicate, or a PR never merged.
    Upstream changed nothing, so there is nothing to port.

Everything else is untriaged. upstream-untriaged.txt is the ratchet: --check fails when an item
is untriaged but not on that list (a new upstream item, or a tag that went away), and when an
item on the list is now accounted for (run --shrink, which only ever removes lines).
"""

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

SERVER = Path(__file__).resolve().parent.parent
ROOT = SERVER.parent
HERE = Path(__file__).resolve().parent
ITEMS = HERE / "upstream-items.json"
BASELINE = HERE / "upstream-untriaged.txt"
LEDGER = SERVER / "API.IntegrationTests" / "Regressions" / "NotApplicable.cs"
REPO = "vrcx-team/VRCX"
SKIP = {"obj", "bin", "node_modules", "target", ".svelte-kit", "build"}

SERVER_TAG = re.compile(r"\b(?:Issue|Pr)\((\d+)\)")
# describe('upstream #1178 ...'), test("upstream #1611 #1758 ..."): every #n right after "upstream".
CLIENT_TAG = re.compile(r"""\b(?:describe|test|it)(?:\.\w+)*\(\s*['"`]upstream((?:\s+#\d+)+)""")
# fn upstream_645_..., fn upstream_1611_1758_... (the test functions; the numbers before the words).
AGENT_TAG = re.compile(r"\bfn\s+upstream((?:_\d+)+)_")
# GitHub's own closing keywords, with #n or a full link to this repository.
FIXES = re.compile(
    r"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s*:?\s+"
    r"(?:https://github\.com/vrcx-team/VRCX/(?:issues|pull)/|#)(\d+)",
    re.I,
)
# [9] = Overlay + "notification time and position",
LEDGER_LINE = re.compile(r"^\s*\[(\d+)\]\s*=\s*(.+?),?\s*$", re.M)
NO_CHANGE = {"not_planned", "duplicate", "unmerged"}


def sources(top: Path, pattern: str):
    for source in top.glob(pattern):
        if SKIP.isdisjoint(source.relative_to(ROOT).parts):
            yield source


def tested() -> dict[int, list[str]]:
    """Each tagged number, with the places (part, file:line) that tag it."""
    found: dict[int, list[str]] = {}

    def add(numbers, part: str, source: Path, text: str, offset: int):
        line = text.count("\n", 0, offset) + 1
        where = f"{part} {source.relative_to(ROOT).as_posix()}:{line}"
        for n in numbers:
            found.setdefault(int(n), []).append(where)

    for source in sources(SERVER, "*Tests*/**/*.cs"):
        text = source.read_text(encoding="utf-8")
        for m in SERVER_TAG.finditer(text):
            add([m.group(1)], "server", source, text, m.start())
    # vitest under client/src and Playwright under client/e2e.
    client = [*sources(ROOT / "client" / "src", "**/*.test.ts"), *sources(ROOT / "client" / "e2e", "**/*.test.ts"),
              *sources(ROOT / "client" / "e2e", "**/*.spec.ts")]
    for source in client:
        text = source.read_text(encoding="utf-8")
        for m in CLIENT_TAG.finditer(text):
            add(re.findall(r"\d+", m.group(1)), "client", source, text, m.start())
    # Unit tests next to the code and integration tests under agent/tests.
    for source in [*sources(ROOT / "agent" / "src", "**/*.rs"), *sources(ROOT / "agent" / "tests", "**/*.rs")]:
        text = source.read_text(encoding="utf-8")
        for m in AGENT_TAG.finditer(text):
            add(re.findall(r"\d+", m.group(1)), "agent", source, text, m.start())
    return found


def not_applicable() -> dict[int, str]:
    return {int(n): reason for n, reason in LEDGER_LINE.findall(LEDGER.read_text(encoding="utf-8"))}


def load_items() -> list[dict]:
    return json.loads(ITEMS.read_text(encoding="utf-8"))


def load_baseline() -> set[int]:
    if not BASELINE.exists():
        return set()
    return {int(line.split()[0].lstrip("#")) for line in BASELINE.read_text(encoding="utf-8").splitlines()
            if line.strip() and not line.startswith("//")}


def write_baseline(numbers: set[int], items: dict[int, dict]) -> None:
    lines = ["// Closed upstream items nobody has triaged yet. Only ever remove lines: run",
             "// upstream-coverage.py --shrink once an item has a test or a NotApplicable entry."]
    lines += [f"#{n} {items[n]['kind']} {items[n]['title']}".rstrip() for n in sorted(numbers)]
    BASELINE.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


def classify(items: list[dict], tags: dict[int, list[str]], skipped: dict[int, str]) -> dict[int, str]:
    """Each item's state: tested, linked, not_applicable, no_change or untriaged."""
    by_number = {i["number"]: i for i in items}
    # A merged PR and the issues it fixes are one fix: a test of either covers both.
    links: dict[int, set[int]] = {}
    for item in items:
        if item["kind"] == "pr" and item["outcome"] == "merged":
            for issue in item.get("fixes", []):
                if issue in by_number:
                    links.setdefault(item["number"], set()).add(issue)
                    links.setdefault(issue, set()).add(item["number"])
    state = {}
    for item in items:
        n = item["number"]
        if n in tags:
            state[n] = "tested"
        elif n in skipped:
            state[n] = "not_applicable"
        elif item["outcome"] in NO_CHANGE:
            state[n] = "no_change"
        elif any(m in tags for m in links.get(n, ())):
            state[n] = "linked"
        else:
            state[n] = "untriaged"
    return state


def refresh() -> None:
    """Re-read every closed issue and PR of upstream through gh and rewrite upstream-items.json."""
    out = subprocess.run(
        ["gh", "api", "--paginate", f"repos/{REPO}/issues?state=closed&per_page=100",
         "--jq", ".[] | {number, title, body, state_reason, pr: .pull_request}"],
        check=True, capture_output=True, text=True, encoding="utf-8",
    ).stdout
    items = []
    for line in out.splitlines():
        raw = json.loads(line)
        if raw["pr"] is not None:
            kind, outcome = "pr", "merged" if raw["pr"].get("merged_at") else "unmerged"
        else:
            kind, outcome = "issue", raw["state_reason"] or "completed"
        item = {"number": raw["number"], "kind": kind, "outcome": outcome,
                "title": " ".join((raw["title"] or "").split())}
        if kind == "pr":
            fixes = sorted({int(n) for n in FIXES.findall(raw["body"] or "")} - {raw["number"]})
            if fixes:
                item["fixes"] = fixes
        items.append(item)
    items.sort(key=lambda i: i["number"])
    old = {i["number"] for i in load_items()} if ITEMS.exists() else set()
    text = "[\n" + ",\n".join(json.dumps(i, ensure_ascii=False) for i in items) + "\n]\n"
    ITEMS.write_text(text, encoding="utf-8", newline="\n")
    new = [i for i in items if i["number"] not in old]
    print(f"{len(items)} closed items, {len(new)} new since the last refresh")
    for item in new:
        print(f"  #{item['number']:<5} {item['kind']:<5} {item['outcome']:<11} {item['title']}")


def summary(items, state, tags, markdown: bool) -> str:
    count = {s: sum(1 for v in state.values() if v == s) for s in
             ("tested", "linked", "not_applicable", "no_change", "untriaged")}
    changed = len(items) - count["no_change"]
    done = count["tested"] + count["linked"] + count["not_applicable"]
    parts = {p: sum(1 for n, places in tags.items() if state.get(n) == "tested" and any(w.startswith(p) for w in places))
             for p in ("server", "client", "agent")}
    pct = 100 * done / changed if changed else 100.0
    if not markdown:
        return (f"closed items: {len(items)}, closed without a change: {count['no_change']}, "
                f"to account for: {changed}\n"
                f"tested: {count['tested']} (server {parts['server']}, client {parts['client']}, "
                f"agent {parts['agent']}), through a linked fix: {count['linked']}, "
                f"not applicable: {count['not_applicable']}, untriaged: {count['untriaged']}\n"
                f"accounted for: {done}/{changed} ({pct:.1f}%)")
    return "\n".join([
        "### Upstream ledger",
        "",
        f"**{done}/{changed} accounted for ({pct:.1f}%)**",
        "",
        "| State | Items |", "| --- | ---: |",
        f"| Tested (server {parts['server']}, client {parts['client']}, agent {parts['agent']}) | {count['tested']} |",
        f"| Tested through a linked fix | {count['linked']} |",
        f"| Not applicable | {count['not_applicable']} |",
        f"| Untriaged | {count['untriaged']} |",
        f"| Closed upstream without a change | {count['no_change']} |",
    ])


def main() -> int:
    # Upstream titles are not all ASCII; a Windows console would otherwise refuse them.
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--todo", type=int, default=0, help="list the N oldest untriaged items")
    parser.add_argument("--grep", default="", help="only untriaged items whose title mentions WORD")
    parser.add_argument("--item", type=int, help="say how one item is accounted for")
    parser.add_argument("--check", action="store_true", help="fail unless the untriaged list matches the baseline")
    parser.add_argument("--shrink", action="store_true", help="remove accounted-for items from the baseline")
    parser.add_argument("--init-baseline", action="store_true", help="write the baseline from scratch (once)")
    parser.add_argument("--refresh", action="store_true", help="re-read upstream's closed items with gh")
    parser.add_argument("--markdown", action="store_true", help="print the numbers as a Markdown table")
    args = parser.parse_args()

    if args.refresh:
        refresh()
    items = load_items()
    by_number = {i["number"]: i for i in items}
    tags = tested()
    skipped = not_applicable()
    state = classify(items, tags, skipped)
    untriaged = {n for n, s in state.items() if s == "untriaged"}
    baseline = load_baseline()

    if args.item is not None:
        n = args.item
        item = by_number.get(n)
        if item is None:
            print(f"#{n} is not a closed upstream item (refresh with --refresh if it closed lately)")
        else:
            print(f"#{n} {item['kind']} ({item['outcome']}): {item['title']}")
            print(f"  state: {state[n]}")
        for where in tags.get(n, []):
            print(f"  tested in {where}")
        if n in skipped:
            print(f"  not applicable: {skipped[n]}")
        related = set(item.get("fixes", [])) if item else set()
        related |= {i["number"] for i in items if n in i.get("fixes", [])}
        for m in sorted(related):
            print(f"  linked: #{m} ({state.get(m, 'not closed')})")
        return 0

    if args.init_baseline:
        if baseline:
            print("the baseline exists; it only shrinks (--shrink)", file=sys.stderr)
            return 1
        write_baseline(untriaged, by_number)
    elif args.shrink:
        write_baseline(baseline & untriaged, by_number)
        print(f"removed {len(baseline - untriaged)} accounted-for items from the baseline")
        baseline = load_baseline()

    print(summary(items, state, tags, args.markdown))

    problems = []
    both = sorted(n for n in tags if n in skipped)
    if both:
        problems.append("tested and also marked not applicable: " + ", ".join(f"#{n}" for n in both))
    if open_tagged := sorted(n for n in tags if n not in by_number):
        print(f"tagged but not closed upstream (yet): {', '.join(f'#{n}' for n in open_tagged)}")
    if args.check:
        if new := sorted(untriaged - baseline):
            problems.append("untriaged and not on the baseline (add a test or a NotApplicable entry):\n"
                            + "\n".join(f"  #{n} {by_number[n]['kind']} {by_number[n]['title']}" for n in new))
        if stale := sorted(baseline - untriaged):
            problems.append("accounted for but still on the baseline (run --shrink): "
                            + ", ".join(f"#{n}" for n in stale))

    todo = sorted(untriaged)
    if args.grep:
        todo = [n for n in todo if args.grep.lower() in by_number[n]["title"].lower()]
    for n in todo[: args.todo]:
        item = by_number[n]
        print(f"  #{n:<5} {item['kind']:<5} {item['title']}")

    for problem in problems:
        print(f"error: {problem}", file=sys.stderr)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
