# The upstream ledger

Every closed issue and PR of [vrcx-team/VRCX](https://github.com/vrcx-team/VRCX) is accounted
for here, whichever part of VRCXD owns it, and CI checks it (`.github/workflows/repo.yml`, job
`upstream-ledger`, which also writes the coverage table to the run's summary).

| File | What |
| --- | --- |
| `items.json` | Every closed item: number, issue or PR, how upstream closed it (completed, not planned, duplicate, merged, unmerged), the title, and for a merged PR the issues its body says it fixes. Titles only; never copy bodies, comments or diffs into the repo |
| `not-applicable.json` | The items no part tests, each with the part that owns it (`server`, `client`, `agent`, or `none` for what the port has no counterpart of), the kind of reason (`kinds` in the file) and a short note |
| `untriaged.txt` | The ratchet: items nobody has triaged yet. It only ever shrinks |
| `coverage.py` | Reads the three and the tests' tags, prints the numbers, checks the ratchet. `test_coverage.py` tests it (`python -I -m unittest discover -s upstream -t upstream`, run by `repo.yml`) |

An item is accounted for when:

- a test carries its tag (below);
- it is a merged PR and an issue it fixes is tested, or the other way round (one fix, one test);
- it has an entry in `not-applicable.json`;
- upstream closed it without a change: an issue closed as not planned or a duplicate, or a PR
  never merged. There is nothing to port.

CI fails when an item is untriaged and not on `untriaged.txt` (a tag or an entry that went away,
or a new upstream item the weekly refresh has not listed yet), when an item on `untriaged.txt`
has since been accounted for (run `--shrink`), when an
item is both tagged and in `not-applicable.json`, and when an entry there lacks a known part,
kind or note. CI also checks that each server tag uses `Issue` or `Pr` according to `items.json`.
The summary reports direct and linked tests for completed issues and merged PRs separately
from the accounting total. Exclusions count toward accounting only.

`LedgerTests` (API.IntegrationTests) and `UpstreamTagTests` (Common.Tests) hold the
server's tags to the same file.

```sh
python -I upstream/coverage.py                          # coverage: accounted for / to account for
python -I upstream/coverage.py --todo 20 --grep friend  # untriaged, oldest first
python -I upstream/coverage.py --item 1455              # where one item is tested, or why not
python -I upstream/coverage.py --shrink                 # after tagging: drop it from the ratchet
python -I upstream/coverage.py --check                  # what CI runs
python -I upstream/coverage.py --refresh                # re-read upstream's closed items (needs gh)
python -I upstream/coverage.py --refresh --add-new      # and put the newly closed ones on untriaged.txt
```

The ledger refreshes itself: `.github/workflows/upstream-refresh.yml` runs `--refresh --add-new
--check` every Wednesday (or by hand, `workflow_dispatch`) and commits `items.json` and
`untriaged.txt` to develop as `test: refresh the upstream ledger` when they changed, through
GitHub's API so the commit is signed. New items only ever go on `untriaged.txt`, never into
`not-applicable.json`: that takes a person, or an agent, reading them. A refresh without
`--add-new` leaves the list as it is, so `--check` fails until each new item has a test, an
entry, or is added. `port-upstream` refreshes with every port.

## Triaging an item

1. **Pick one.** `--todo 20 --grep friend` lists items with neither a test nor an entry.
2. **Read it.** `gh issue view <n> -R vrcx-team/VRCX --comments`, or `gh pr view` and
   `gh pr diff` for a PR. Read only; never comment. The issue says what users saw; a PR's diff
   is usually the clearest statement of the expected behaviour. Then find where the port does
   the same thing: `server/` (sync, ingestion, endpoints, notifications), `client/src` (UI and
   its logic), `agent/src` (game log, launch, screenshots, overlay).
3. **Decide.** Test it in the part that owns the behaviour. It is not applicable when it lives
   only in the original's Electron/CEF shell, installer or updater, when it is a question or
   support request, when the VRChat behaviour it is about is gone, or when it is a feature the
   port deliberately dropped. Add an entry to `not-applicable.json`, in number order:

   ```json
   {"number": 9, "part": "agent", "kind": "overlay", "note": "notification time and position"}
   ```

4. **Tag the test.** A comment alone ("upstream issue 1234") is not counted.
   - **Server** (`server/*Tests*/`): `[Test, Issue(1234)]` or `Pr(1234)`, and the test's name
     starts `Issue_1234_` or `Pr_1234_`. How to write one: "Upstream regression tests" in
     `server/Testing/README.md`.
   - **Web client** (vitest in `client/src/**/*.test.ts`, Playwright in `client/e2e/`): a
     `describe`, `test` or `it` title that starts `upstream #1234`, for example
     `test('upstream #1610 private to bottom puts private locations last', ...)`. Several:
     `upstream #1611 #1758 ...`.
   - **Agent** (`agent/src/**/*.rs`, `agent/tests/`): the test function is named
     `upstream_1234_<what must hold>` (`upstream_1611_1758_...` for several).

   Issues and PRs share GitHub's numbers, so `#n` names either. An existing test that already
   reaches the behaviour only needs the tag: read it first to be sure it does.
5. **Shrink.** `--shrink`, then `--check`.

A test that shows the port has the bug stays in, skipped (`[Skip("Bug: ...")]`, `test.skip`,
`#[ignore = "Bug: ..."]`), and is reported; do not fix production code from a triage change.
