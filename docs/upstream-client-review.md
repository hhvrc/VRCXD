# Review of the client-only upstream items

A second look, on 2026-12-26, at the 223 closed upstream items the ledger
(`upstream/not-applicable.json`) had as `client-only`, and at four open issues. An entry was stale
when the port now has the UI the item is about, so a test can hold it.

## Open issues

| Issue | Outcome |
| --- | --- |
| #1770 friend order | Fixed. Private to Bottom orders open, private, then restricted locations. Same Instance groups skip age-gated instances while Show Age-Gated Instances is off. |
| #1722 moderation list goes back to page 1 | The table keeps its page when a row is removed. A browser test covers this. |
| #1126 ISO 8601 dates | Fixed for short dates (`MM-DD HH:mm`) and days (`YYYY-MM-DD`); long dates already followed it. The `T` separator the issue also mentions was not adopted. |
| #1833 denser tables | Added as Dense, in the menu and in Settings > Interface. |

## Closed items that were stale

- **Translations.** 92 pull requests only changed translated text. `translations.test.ts`
  checks strings those changes touched, in the wording the port ships now.
- **Behaviour that existing tests already reached.** Those tests carry the numbers now, some with
  a further assertion (#1140, #1478).
- **Behaviour without a test.** Covered in `upstream-client-review.test.ts`, by vitest under
  `src/lib/__tests__` and by Playwright under `client/e2e`.

The review found and fixed two faults: a cell's text could draw over the next column (#1654), and
favorite group visibility was always in English (#1645).

## What stays not applicable

92 entries. They are restyles and theme CSS, Vue refactors and file moves, README and tooling
changes, and pages the port does not have. Browser tests cover the group moderation panel on short screens (#1580) and long world names when inviting from New Instance (#1671).

#721 now covers invite ordering and bulk selection. #1653 checks the Boop dialog on a short screen.

The port supports custom CSS. The original window animations (#453) and the specific bundled theme that conflicted with custom CSS (#625) remain outside this client.
