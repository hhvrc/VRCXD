# Upstream coverage recheck, 26 December 2026

A second look at the 544 exclusions in `upstream/not-applicable.json`, and at six open upstream items
that applied to the port but had no tagged test.

## Numbers

From `python -I upstream/coverage.py`:

| | Before | After |
| --- | --- | --- |
| Closed items to account for | 1448 | 1448 |
| Tested directly | 896 | 905 (server 271, client 529, agent 113) |
| Tested through a linked fix | 8 | 8 |
| Direct or linked | 904 (62.4%) | 913 (63.1%) |
| Not applicable | 544 | 535 |
| Untriaged | 0 | 0 |

## How the exclusions were checked

The title and the recorded reason of all 544 were read. Where the port does something comparable,
29 upstream threads and the port's code were read as well. Items about the original's shell,
installer, themes and refactors were not opened again.

## Exclusions that became tests

| Item | Test |
| --- | --- |
| #138 desktop notifications tied to the overlay | `DesktopNotificationIndependenceTests`, new |
| #320 an update that fails ends the app | `upstream_320_...` in `agent/src/update.rs`, new. It covers the file swap; the update loop carrying on was read, not tested |
| #784, #884, #906 merging two histories | The existing two-database import test for #1683, tagged |
| #1608 pointer cursor in the sidebars | `client/e2e/upstream-recheck.test.ts`, new |
| #1652 note and memo dialog off the screen | `client/e2e/upstream-recheck.test.ts`, new |
| #1634 dark text on a dark notification | `upstream-recheck.test.ts` (vitest), with a dark app theme on a light system |
| #1131 upload resizing | The same test file checks resizing and padding through the browser canvas API with a substitute image and canvas |

## Open items

| Item | Test |
| --- | --- |
| #1994 | The existing queue IPC test, tagged |
| #1995 | `DiscordAgeRequirementTests`, new: with the instance shown, off by default, and never for a hidden instance |
| #1981 | The existing server test and two browser tests, tagged |
| #1959 | The existing friend export test, tagged. It runs the export's SQL, not the backup container's nightly loop |
| #1956 | The existing bio translation browser test, tagged, which now also checks that the displayed bio is what is sent. The translation service is a stand-in |
| #1889 | New browser test: the instances are in a tab, and the world's numbers and Copy ID stay visible beside every tab |

## Client fixes

The toaster now follows the selected app theme. A dashboard can also be created on a LAN page
served over plain HTTP, where the browser offers random bytes but lacks randomUUID.
Both regressions run in the client suite.

## Scope

The world pop-up still opens on Instances (#1889). The port keeps a single preferred region
as the original does (#731). The sidebar group headings have no special CSS class (#1118).
The ledger measures tested behavior and documented decisions. It does not measure the fraction
of the desktop application reproduced.
