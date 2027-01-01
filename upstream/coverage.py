"""The ledger of closed vrcx-team/VRCX issues and PRs: which are tested, which do not apply, which
upstream closed without a change, and which nobody has looked at yet.

Usage (Python 3.11+, no packages; --refresh also needs the gh CLI):
    python -I upstream/coverage.py                 # the coverage numbers
    python -I upstream/coverage.py --todo 20 --grep friend
    python -I upstream/coverage.py --item 1979     # where one item is accounted for
    python -I upstream/coverage.py --check         # CI: the untriaged list only shrinks
    python -I upstream/coverage.py --shrink        # drop items that are now accounted for
    python -I upstream/coverage.py --refresh       # re-read upstream's closed items
    python -I upstream/coverage.py --refresh --add-new   # and list the new ones as untriaged (CI, weekly)

Every closed upstream item lives in upstream/items.json (number, kind, how upstream closed it, its
title and the items it says it fixes), so the ledger runs from the repo alone, in CI too. An item
is accounted for when it is

  - tested: a tag in a test, by the conventions in upstream/README.md:
      server: [Issue(n)] / [Pr(n)] attributes under server/*Tests*/;
      web client: a vitest or Playwright describe/test/it title starting "upstream #n" under
        client/src/ or client/e2e/;
      agent: a Rust test function named upstream_<n>_... under agent/src/ or agent/tests/;
  - tested through a link: a merged PR whose body says it fixes an issue, where one of the two is
    tested (the PR's fix is the issue's fix, so one test pins both);
  - not applicable: an entry in upstream/not-applicable.json, which names the part that owns it
    (server, client, agent, or none for what no part has) and the kind of reason;
  - closed without a change: an issue closed as not planned or a duplicate, or a PR never merged.
    Upstream changed nothing, so there is nothing to port.

Everything else is untriaged. upstream/untriaged.txt is the ratchet: --check fails when an item
is untriaged but not on that list (a new upstream item, or a tag that went away), and when an
item on the list is now accounted for (run --shrink, which only ever removes lines). Only
--refresh --add-new adds lines, and only for items upstream closed since the last refresh; the
weekly workflow upstream-refresh.yml runs it.
"""

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
SERVER = ROOT / "server"
ITEMS = HERE / "items.json"
BASELINE = HERE / "untriaged.txt"
LEDGER = HERE / "not-applicable.json"
REPO = "vrcx-team/VRCX"
SKIP = {"obj", "bin", "node_modules", "target", ".svelte-kit", "build"}

SERVER_TAG = re.compile(r"\b(Issue|Pr)\((\d+)\)")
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
NO_CHANGE = {"not_planned", "duplicate", "unmerged"}


def sources(top: Path, pattern: str):
    for source in top.glob(pattern):
        if SKIP.isdisjoint(source.relative_to(ROOT).parts):
            yield source


def tested(kinds=None, problems=None) -> dict[int, list[str]]:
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
            kind, number = m.groups()
            expected = (kinds or {}).get(int(number))
            if expected and kind.lower() != expected and problems is not None:
                line = text.count("\n", 0, m.start()) + 1
                problems.append(f"{source.relative_to(ROOT).as_posix()}:{line} #{number} has type {expected}, tagged {kind}")
            add([number], "server", source, text, m.start())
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


def not_applicable() -> tuple[dict[int, str], list[str]]:
    """Each not-applicable number with its reason in words, and what is wrong with the file."""
    ledger = json.loads(LEDGER.read_text(encoding="utf-8"))
    parts, kinds = set(ledger["parts"]), ledger["kinds"]
    found: dict[int, str] = {}
    problems = []
    numbers = [entry["number"] for entry in ledger["items"]]
    if numbers != sorted(set(numbers)):
        problems.append("not-applicable.json: items must be sorted by number, each once")
    for entry in ledger["items"]:
        n = entry["number"]
        if entry.get("part") not in parts:
            problems.append(f"not-applicable.json #{n}: part must be one of {sorted(parts)}")
        if entry.get("kind") not in kinds:
            problems.append(f"not-applicable.json #{n}: kind must be one of {sorted(kinds)}")
        if not (entry.get("note") or "").strip():
            problems.append(f"not-applicable.json #{n}: say why in note")
        found[n] = f"{entry.get('part')}, {kinds.get(entry.get('kind'), entry.get('kind'))}: {entry.get('note')}"
    return found, problems


def load_items() -> list[dict]:
    return json.loads(ITEMS.read_text(encoding="utf-8"))


def load_baseline() -> set[int]:
    if not BASELINE.exists():
        return set()
    return {int(line.split()[0].lstrip("#")) for line in BASELINE.read_text(encoding="utf-8").splitlines()
            if line.strip() and not line.startswith("//")}


def write_baseline(numbers: set[int], items: dict[int, dict]) -> None:
    lines = ["// Closed upstream items nobody has triaged yet. Remove a line with upstream/coverage.py",
             "// --shrink once its item has a test or a not-applicable.json entry. Lines are only added",
             "// by --refresh --add-new, for items upstream closed since the last refresh."]
    # An item upstream reopened is no longer in items.json; it leaves the list with its line.
    lines += [f"#{n} {items[n]['kind']} {items[n]['title']}".rstrip() for n in sorted(numbers) if n in items]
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


def fetch() -> str:
    """Every closed issue and PR of upstream, one JSON object a line, through gh (public data)."""
    return subprocess.run(
        ["gh", "api", "--paginate", f"repos/{REPO}/issues?state=closed&per_page=100",
         "--jq", ".[] | {number, title, body, state_reason, pr: .pull_request}"],
        check=True, capture_output=True, text=True, encoding="utf-8",
    ).stdout


def parse_items(lines: str) -> list[dict]:
    """GitHub's issues as fetch() prints them, as items.json holds them, in number order."""
    items = []
    for line in lines.splitlines():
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
    return items


def refresh(lines: str | None = None) -> set[int]:
    """Rewrite items.json from upstream and hand back the numbers it did not hold before."""
    items = parse_items(fetch() if lines is None else lines)
    old = {i["number"] for i in load_items()} if ITEMS.exists() else set()
    text = "[\n" + ",\n".join(json.dumps(i, ensure_ascii=False) for i in items) + "\n]\n"
    ITEMS.write_text(text, encoding="utf-8", newline="\n")
    new = [i for i in items if i["number"] not in old]
    print(f"{len(items)} closed items, {len(new)} new since the last refresh")
    for item in new:
        print(f"  #{item['number']:<5} {item['kind']:<5} {item['outcome']:<11} {item['title']}")
    return {i["number"] for i in new}


def add_new(baseline: set[int], new: set[int], untriaged: set[int]) -> set[int]:
    """The baseline with the newly closed items nobody has accounted for yet. Only new items are
    added: an older item that is untriaged again lost its tag or its entry, and --check says so."""
    return baseline | (new & untriaged)


def summary(items, state, tags, markdown: bool) -> str:
    # A test can also document a declined proposal. Keep it searchable without
    # counting it as a completed issue or merged PR in either summary.
    outcomes = {i["number"]: "no_change" if i["outcome"] in NO_CHANGE else state[i["number"]] for i in items}
    count = {s: sum(1 for v in outcomes.values() if v == s) for s in
             ("tested", "linked", "not_applicable", "no_change", "untriaged")}
    changed = len(items) - count["no_change"]
    done = count["tested"] + count["linked"] + count["not_applicable"]
    parts = {p: sum(1 for n, places in tags.items() if outcomes.get(n) == "tested" and any(w.startswith(p) for w in places))
             for p in ("server", "client", "agent")}
    pct = 100 * done / changed if changed else 100.0
    covered = count["tested"] + count["linked"]
    rate = covered / changed if changed else 0
    evidence = f"Completed issues and merged PRs with direct or linked tests: {covered}/{changed} ({rate:.1%})"
    if not markdown:
        return (f"closed items: {len(items)}, closed without a change: {count['no_change']}, "
                f"to account for: {changed}\n"
                f"tested: {count['tested']} (server {parts['server']}, client {parts['client']}, "
                f"agent {parts['agent']}), through a linked fix: {count['linked']}, "
                f"not applicable: {count['not_applicable']}, untriaged: {count['untriaged']}\n"
                f"accounted for: {done}/{changed} ({pct:.1f}%)\n{evidence}")
    return "\n".join([
        "### Upstream ledger",
        "", evidence,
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
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--todo", type=int, default=0, help="list the N oldest untriaged items")
    parser.add_argument("--grep", default="", help="only untriaged items whose title mentions WORD")
    parser.add_argument("--item", type=int, help="say how one item is accounted for")
    parser.add_argument("--check", action="store_true", help="fail unless the untriaged list matches the baseline")
    parser.add_argument("--shrink", action="store_true", help="remove accounted-for items from the baseline")
    parser.add_argument("--init-baseline", action="store_true", help="write the baseline from scratch (once)")
    parser.add_argument("--refresh", action="store_true", help="re-read upstream's closed items with gh")
    parser.add_argument("--add-new", action="store_true",
                        help="with --refresh: put the newly closed items on the untriaged list")
    parser.add_argument("--markdown", action="store_true", help="print the numbers as a Markdown table")
    args = parser.parse_args()

    if args.add_new and not args.refresh:
        parser.error("--add-new goes with --refresh")
    new = refresh() if args.refresh else set()
    items = load_items()
    by_number = {i["number"]: i for i in items}
    skipped, ledger_problems = not_applicable()
    tags = tested({n: item["kind"] for n, item in by_number.items()}, ledger_problems)
    state = classify(items, tags, skipped)
    untriaged = {n for n, s in state.items() if s == "untriaged"}
    baseline = load_baseline()
    if args.add_new:
        grown = add_new(baseline, new, untriaged)
        # Reopened items leave the list as it is rewritten (write_baseline).
        if grown != baseline or not baseline <= set(by_number):
            write_baseline(grown, by_number)
            print(f"added {len(grown - baseline)} newly closed items to the untriaged list")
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

    problems = list(ledger_problems)
    both = sorted(n for n in tags if n in skipped)
    if both:
        problems.append("tested and also marked not applicable: " + ", ".join(f"#{n}" for n in both))
    if open_tagged := sorted(n for n in tags if n not in by_number):
        print(f"tagged but not closed upstream (yet): {', '.join(f'#{n}' for n in open_tagged)}")
    if args.check:
        if new := sorted(untriaged - baseline):
            problems.append("untriaged and not on the baseline (add a test or a not-applicable.json entry):\n"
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
    # Upstream titles are not all ASCII; a Windows console would otherwise refuse them.
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    sys.exit(main())
