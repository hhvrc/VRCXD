# Upstream parity review, 26 December 2026

This review covers the 8 open pull requests and 36 open issues in vrcx-team/VRCX at the time of the review. The source baseline is `d3a4de58`. The open changes were read separately from their pull request heads. They have not been merged into `legacy/`. Closing an issue on GitHub is up to upstream.

## Open pull requests

| PR | VRCXD behavior and limits |
| --- | --- |
| 1994 | The agent's VRCX pipe receives InstanceQueue events for the account identified on that PC. Position, ready and removal messages use the existing IPC transport. |
| 1992 | Group details, posts and calendar load concurrently. The first post page and previously opened group are usable early. User and world dialogs already show stored details, favorite cards share the launch dialog and Charts avoids the upstream per-row timezone conversion. |
| 1990 | Avatar search shows a single error and treats a provider refusal separately from a missing avatar. |
| 1986 | Launch Options accepts a per-account numeric profile. Older agents refuse an explicit profile to prevent launching the wrong account. Crash relaunch keeps the original arguments. |
| 1980 | Hot Worlds ranks groups using known memberships and friends seen in group instances over the selected days. Group member lists, search and moderation reads populate visible memberships. Visits are distinguished from membership. No full crawl runs. |
| 1883 | The original's Linux desktop package and app ID do not describe the headless agent. |
| 1772 | Imported 155 missing French messages from `cd53724d`. Existing translations stay pinned to the bundled version until upstream merges them. |
| 1527 | Screenshot Metadata already provides a navigable thumbnail grid for folders and PC Photos. |

## Open issues

| Issues | VRCXD behavior and limits |
| --- | --- |
| 1995 | Discord can show an instance's 18+ requirement. It is off by default and private presence still clears it. |
| 1991 | The long-running store is PostgreSQL. The original's SQLite connection and WAL setup are absent. |
| 1989 | The agent follows the logs of all running clients at once, and the server keeps their stays apart, in one account or in several. Shared PC actions, Discord, the pipe and overlays follow the first active account or the preferred running account. Actions and notifications prefer the PC playing that account. Secondary desktop toasts are opt-in. When two accounts share a PC, opening an instance falls back to a self-invite to avoid handing it to the wrong game. |
| 1988, 1225 | User Notes includes non-friends, search, last seen and a multi-select copy to memos. Existing memo text is preserved. Copying leaves the VRChat note in place. A separate confirmation can free one slot after checking the live note and the memo. |
| 1987, 1921, 1705, 1686 | The original's desktop window and embedded renderer are absent. See the [desktop review](upstream-desktop-review.md). |
| 1985 | Launch actions wrap to keep the mode selector reachable with long translations. |
| 1984 | Set a minimum visit length or keep requests only from players in the current game-log instance. Without a current game-log room, visit history applies. Optional filters also decline by minimum account age, minimum trust rank and words in the bio or pronouns. They read stored data only, and a missing detail never declines. |
| 1982 | Move a favorite between groups from its picker. VRChat uses two requests. If adding fails, the client attempts to restore the original group. |
| 1981 | A verified user can already change Display Age Verification in the profile. |
| 1977 | Bulk delete applies to the selected local notification log entries. Selected friend requests can be accepted, and selected friend requests, invites and invite requests declined, on VRChat one request at a time after a confirmation. Selected invites or invite requests can share a saved reply. Supported group responses use each notification’s own data. Invite-back and boop-back actions send once per person after confirmation. Ownership transfers and links remain individual. |
| 1974 | Per-world patterns in the PC configuration can emit bounded custom game events. Settings → Advanced edits and previews rules locally. Export the rules to the PC configuration before leaving the page. |
| 1970, 1930 | Bio changes and channel-specific notification filters are supported. A channel can count its own favorite groups; one without follows the account's selection. |
| 1968, 645 | The profile is remembered per account and passed on launch. Steam configuration files are left alone. |
| 1960, 1361 | The Linux agent uses its own TLS stack and reads the Proton registry file directly. |
| 1959 | Compose can export a nightly JSON friend list with `BACKUP_FRIENDS=true`. The schedule follows database backups. |
| 1958, 1707, 325 | Handle late SteamVR startup, normal game exit with logging disabled and Windows voices installed only for 32-bit applications. Hardware checks remain. |
| 1956 | The profile translates the same bio value that it displays. A live translation provider was not exercised. |
| 1936 | Instance Activity and Previous Instance show occupancy over time and the peak. |
| 1889 | World details have an Instances tab. The memo and description remain below the list. |
| 1833, 1770, 1722, 1126 | Dense tables, restricted-instance sorting, page retention after moderation deletion and ISO short dates. See the [client review](upstream-client-review.md). |
| 1739 | See PR 1980 for stored membership coverage. |
| 1713 | The current Player List filters by shared groups from stored, visible memberships. A missing membership is inconclusive. |
| 1545 | Linux can show wrist and headset overlays through an opt-in OpenXR session on runtimes supporting `XR_EXTX_overlay`. Tested on Monado with simulated hardware. Windows still uses SteamVR. |
| 1165 | Edit tags from Manage on favorite friends, worlds and avatars. Search with `#tag` across local and VRChat groups. Saving a target shares its tags across that account’s browsers. Older browser-only labels stay local until saved. |

## Rechecking the 707 prior exclusions

The [desktop review](upstream-desktop-review.md) covers 263 desktop, overlay and packaging entries. The [client review](upstream-client-review.md) covers 223 client-only entries. The remaining 221 entries comprised 155 questions or support requests and 66 obsolete behaviors. Review of the titles and exclusion reasons found four more testable behaviors in that last set.

- #478 now exercises the link from a group's header to its owner.
- #480 now exercises the platform display when Discord instance details are off.
- #585 now exercises sending pronouns to the account's profile.
- #1505 now exercises elapsed time on Friends Locations cards.

The remaining support and obsolete items include discontinued endpoints, the removed world persistence service, migrations between original SQLite installations, one-off service failures, configuration questions and declined proposals. The ledger records the reason for each. Some items are feature differences even where upstream closed them. Accounting coverage does not imply every feature is implemented.

After the [exclusion recheck](prepush-coverage.md), 905 of 1,448 closed items requiring a decision have direct tests and 8 have a linked fix with tests (913 total, 63.1%). The remaining 535 have documented exclusions. No closed item is awaiting triage. Of the 44 open items reviewed, 38 have direct test tags.
