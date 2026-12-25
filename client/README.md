# VRCXD web client (SvelteKit)

The browser UI for the server in `../server`, and the replacement for the original
Electron/CefSharp client (now in `../legacy`). Opened from any device on the LAN/VPN; the
PC that runs VRChat runs the agent in `../agent`, which ships game logs and does what needs the PC.

- **Frontend**: SvelteKit, fully prerendered (`export const prerender = true` in
  `src/routes/+layout.ts`) via `@sveltejs/adapter-static`. All dynamic data comes from the
  server at runtime, never from a request-time backend.
- **API**: `src/lib/api/client.ts`, a thin `fetch` wrapper over the server's REST routes (`/1/...`)
  with the API token header, problem-details errors and the response types. Pages call
  `api.get(...)` from `onMount`/`$effect`, never at module top level.
- **Live**: `src/lib/api/live.svelte.ts` keeps one websocket to `/1/ws` (binary protobuf frames,
  `ServerMessage` in) open for every page that asks for it, and applies the `ServerEvent`s to
  a shared store: presence per user, who is in which instance, and the raw event list. The
  TypeScript types come from `../server/Common/Protos/vrcx_live.proto` via `buf.gen.yaml`
  (protobuf-es; `pnpm run generate`, run automatically before dev/build/check).
- **Design system**: Tailwind v4 + `shadcn-svelte`, matching the Vue app's own stack
  (`src/app.css` ports its design tokens, `src/lib/components/ui/` holds the primitives).

## Status

Ported against the server's current endpoints: the token and VRChat login gates, friend list,
friend log, friends map, player list, user page (profile, memo, history, friend actions),
notifications, moderation, the three favorites pages, game log (instance visits), user search,
settings (accounts, app settings, sync, token), the feed (stored history plus live refresh),
the charts (instance activity, mutual friend network, hot worlds, and the Activity page over the server's social aggregates), my avatars, and the
tools page (group lists, calendar, info push, exports, invite messages, reports, purchase history). Tools that are
not here yet say so on their card.

Notifications are decided by the server (`server/README.md`, Notifications), so the PC's toast,
the overlays, the wrist feed and the [webhooks](../docs/multiple-webhooks.md) work with this client closed. The client edits the
account's notification settings (Settings, Notifications: a scope per channel and kind of event,
when each channel shows, Do Not Disturb), shows the toasts and speaks the lines the server sends
one listening tab per account (`src/lib/notifications/noty.svelte.ts`). When no tab handles
audio, the assigned agent plays the alarm and requests the desktop voice by name. On first
load the web client offers the server the
settings it used to keep in `localStorage`, which the server takes only if the account has none.
The browser voice index stays in `localStorage`. Choosing a voice also saves its name for
the agent. The desktop name can be edited separately. Browsing for a sound saves the
original only in this browser. Copy to server sends the first minute as mono samples for
the assigned PC. Remove server copy keeps the browser file. Choosing another file or
resetting the alarm removes the server copy.

## Developing

```sh
pnpm install
pnpm run dev
```

REST calls and the websocket are proxied to a running server, `http://localhost:5280` by
default; override with `VRCX_SERVER_URL`.

## Checking and testing

```sh
pnpm install --frozen-lockfile
pnpm run check                      # generates the proto and message code, then svelte-check
pnpm test                           # vitest: the modules under src/lib (src/**/*.test.ts)
pnpm exec playwright install chromium   # once
pnpm run test:e2e                   # Playwright in e2e/ against server/Testing.E2EHost (needs Docker)
```

CI runs `check`, `lint`, `test` and `build`. The e2e setup is in `server/Testing/README.md`. UI text is
paraglide messages (`m.*`) from `src/lib/localization/en.json`; the other locale files are the
original's translations.

## Building

```sh
pnpm run build
```

Produces the prerendered static site in `build/`, for the server to serve.
