# VRCXD

VRCXD is a self-hosted companion for VRChat, built from [VRCX](https://github.com/vrcx-team/VRCX).
It keeps track of your friends, their status and locations, your game log and your feed, and
shows it all in a web UI you can open from any device on your network.

**Why VRCXD: the D is for daemon.** The server runs on its own machine (a home server, any machine that stays on) and
keeps tracking while your PC and the game are off. The web UI and the PC agent connect to it
when they are running. Game logs and desktop actions require the PC agent.

## Choose a setup

- **One PC** · [Start with SQLite](docs/local.md). Tracking runs while the local server is on.
- **Always on** · [Deploy the server](server/README.md) and [connect the desktop agent](agent/README.md).
- **Moving from VRCX** · [Compare and import your history](server/LegacyImport/README.md).
- **Optional assistant** · [Set up shortcuts and voice](docs/voice.md) or [see how requests and data flow](docs/assistant-architecture.md).

[Browse the documentation](docs/README.md) for setup guides, privacy boundaries and developer references.

## Based on VRCX

VRCXD is a port of [VRCX](https://github.com/vrcx-team/VRCX) by pypy, Natsumi and the VRCX
contributors. Its features, settings, wording and layout come from VRCX, and most of the work
here is carrying them over from a desktop app to a server and a browser. All credit for the
original design goes to the VRCX team. VRCXD is not made or supported by them: report problems
with VRCXD here, not to VRCX.

For a single PC, [local mode](docs/local.md) serves the same web client and stores data
in SQLite without Docker, PostgreSQL or Redis. It tracks while the PC and local server are on.

Both modes can compare an original VRCX database with their own history and import it from the
Settings page. See [importing VRCX history](server/LegacyImport/README.md).

## The parts

| Part | Where | What it does |
| --- | --- | --- |
| Server | `server/` | ASP.NET Core with Postgres and Redis or local SQLite. Holds the VRChat sessions, listens to VRChat's pipeline websocket, syncs friends, favorites, groups and notifications on a schedule, stores the history and serves REST, a live websocket and optional [MCP tools](docs/assistant-architecture.md). |
| Web client | `client/` | SvelteKit, built to a static site and served by Caddy next to the API. The UI: friends, feed, friend log, game log, notifications, favorites, charts, tools and settings. |
| Agent | `agent/` | A background Rust program for the PC that runs VRChat, with settings available from its tray menu. Reads VRChat's log and ships it to the server, runs the actions that need the PC (launching VRChat, joining an instance, writing screenshot metadata) and the original's named pipe for other programs. |
| Optional speech worker | [voice/](voice/README.md) | Recognizes commands on a compatible worker. Optional services answer questions and run read-only Hermes research. Voice starts disabled. [Shortcuts, microphone calibration and vocabulary](docs/voice.md) |

`legacy/` holds the original VRCX code the port was made from (its `src/`, `Dotnet/` and build
files), kept for reference and for following upstream changes. Nothing in it is built or shipped.

## Getting started

To run everything on one PC, follow [local mode](docs/local.md). For the always-on server:

- Run the server stack with Docker Compose: `server/README.md`, section Deploy. It starts
  Postgres, Redis, the API, the web client and a nightly database backup.
- Open the web address, enter the API token and log in to VRChat.
- On the PC that runs VRChat, point the agent at the same address and token and start it at login:
  `vrcxd-agent setup --server <address> --token <token>`, then `vrcxd-agent install` (`agent/README.md`).

For development: `server/README.md` (build, tests, configuration), `client/README.md`,
`agent/README.md` and `server/Testing/README.md` (the integration test harness).
`.github/CONTRIBUTING.md` has the rules for changes. `AGENTS.md` holds the same rules for AI
coding agents (Claude Code, Codex and others), with the commands each part's CI runs.

## Is this against VRChat's TOS?

Like VRCX, VRCXD uses the VRChat API and does not modify the game. It is not a mod or a cheat.
For VRChat's stance on API use, see the #faq channel in the VRChat Discord.

---

VRCXD is not endorsed by VRChat and does not reflect the views or opinions of VRChat or anyone
officially involved in producing or managing VRChat properties. VRChat and all associated
properties are trademarks or registered trademarks of VRChat Inc. VRChat © VRChat Inc.

Licensed under the MIT License, see `LICENSE`.
