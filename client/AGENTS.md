# Web client: rules for coding agents

The root `AGENTS.md` applies here too. `README.md` describes the stack and layout.

## Commands

```sh
pnpm install --frozen-lockfile
pnpm run check        # buf generate + paraglide compile, then svelte-check; must report 0 errors
pnpm run lint         # oxlint, correctness rules only (.oxlintrc.json); must report nothing
pnpm test             # vitest over src/**/*.test.ts (run check or generate first on a fresh checkout)
pnpm run test:e2e     # Playwright; builds, starts server/Testing.E2EHost (Docker) and vite preview
pnpm exec playwright install chromium   # once, before the first e2e run
pnpm run dev          # proxies /1/... to VRCX_SERVER_URL, default http://localhost:5280
```

Component tests are named `*.svelte.test.ts`: vitest runs them as the `component` project, in
happy-dom with Svelte's browser build, and they mount with `@testing-library/svelte`; every other
test stays in node (`unit`).

The linter checks correctness only and there is no formatter: match the indentation and style of
the file you edit. A rule that is wrong about a line is switched off on that line with
`// oxlint-disable-next-line <rule>` and the reason; a rule goes off in `.oxlintrc.json` only when
it is noise everywhere, with a one-line reason there.

## Rules

- Svelte 5 runes everywhere (`$state`, `$derived`, `$effect`, `$props`); runes mode is forced in
  `vite.config.ts`. No legacy `export let` or `$:`.
- Put logic in plain modules under `src/lib/<area>/` (`.ts`, or `.svelte.ts` when it holds runes
  state) and keep components to rendering. Test those modules in `src/lib/__tests__/<name>.test.ts`.
- Import library code as `#lib/...` (the `imports` map in `package.json`).
- REST goes through `src/lib/api/client.ts` (`api.get`, ...), from `onMount` or `$effect`, never at
  module top level: every route is prerendered.
- Live data comes from `src/lib/api/live.svelte.ts` today. Do not add new "event, then refetch"
  pairs; live data is moving to server topics (root `AGENTS.md`).
- Target: one store per live topic, `src/lib/live/topics/<topic>.svelte.ts`, a thin `$state`
  shell over a pure reducer module `<topic>.ts` (`applySnapshot`, `applyDelta`) with vitest
  tests. `src/lib/people/sidebar-events.ts` is the existing example of the pure-reducer style.
  Components do not call `#lib/api/client` for a feature that has a store.
- `src/lib/__tests__/architecture.test.ts` is the ratchet: it lists the components and pages that
  still request a store feature's REST paths themselves, and fails on a new one or on a line that
  no longer applies. The list may only shrink; never add to it to make a change pass. The friend
  list is read through `sidebarData` (`ensureFriends()` for a one-off lookup), never `GET friends`.
  The same goes for the notifications list (`notificationCenter`; the older log through
  `loadNotificationLog`) and the current instance (`CurrentInstanceView`, never `GET player-list`).
  A new topic's store adds its REST paths to `storeFeatures` there.
- Keyboard shortcuts are one table, `src/lib/nav/shortcuts.ts`, which both the key listener and the
  shortcuts dialog read. Add a key there, not as a `keydown` listener of its own, and never bind a
  combination `browserOwns` names.
- The same file holds the swallowed-error ratchet. It counts, per file under `src`, the errors
  that are dropped: `.catch(() => {})`, `.catch(() => null)` and its like, and a `catch` block
  that is empty or holds only a comment. `stillSwallowed` lists the counts from when the rule came,
  grouped by why each was left; a count may only go down, and the test fails when a file swallows
  more than its count or when a count is higher than what the file still does. A failure of
  something the user asked for is shown: `toastError` (`src/lib/helpers/feedback.ts`), or the
  error text the component already has. When you report one of the listed cases, lower its count.
- Do not add notification or wrist-feed decision logic here. The server decides (root
  `AGENTS.md`); `src/lib/notifications/noty.svelte.ts` only carries out the `BrowserNotification`
  events it is sent (a toast, speech, the chime), edits the account's settings over REST and runs
  the one-time import of what the browser kept in `localStorage`. The ratchet in
  `architecture.test.ts` fails when anything else raises a browser notification, relays to the
  agent or reads the stored filters.
- UI text comes from paraglide messages: `import { m } from '#lib/paraglide/messages.js'`, then
  `m.some_key()`. Add keys to `src/lib/localization/en.json` only (skill `client-i18n-string`).
- Generated, git-ignored, never edited: `src/lib/gen/` (protobuf-es from
  `server/Common/Protos/vrcx_live.proto`) and `src/lib/paraglide/`.
- Behaviour, wording and layout follow the original (`legacy/src`). Say in a comment which part of
  the original a module ports ("the original's `launchGame`") and why the port differs where it
  does, for example "there is no window to flash from a browser tab".
