# Upstream desktop, overlay and packaging review, 26 December 2026

## Scope

Every entry of kind `desktop` (38), `overlay` (21) and `packaging` (204) in
`upstream/not-applicable.json`, and twelve open upstream issues about Linux and the desktop app,
checked against the agent. An exclusion stays when it is about the original's window, browser
shell, installer or build. It is stale when the agent does the same job and could fail the same way.

## Gaps found and fixed

| Upstream | What was wrong in the agent | Now |
| --- | --- | --- |
| #256 | A SteamVR that crashed and came back between two looks at the processes kept a dead overlay connection | The connection is tied to the SteamVR process and made again for another one |
| #1958 (open) | The app launcher chose the `vr` folder at the moment VRChat was seen, before SteamVR was up | SteamVR may follow within two minutes; a game known to run in desktop mode is left alone |
| #1707 (open) | With the game log turned off while playing, quitting looked like a crash and could relaunch the game | How VRChat closed is noted with the game log off too |
| #239, #260, #325 (open) | Speech used 64-bit SAPI only, which does not list 32-bit voices | The named voice is looked for in both, then the default one speaks |
| #787 | A build offered under another version than its own would be installed without end | A build that is already in place is not installed again |

## Exclusions that are stale

The following 24 items now have tagged agent tests and have left the exclusion list.

20, 70, 83, 89, 101, 199, 239, 256, 260, 299, 341, 634, 743, 787, 839, 953, 966, 1255, 1333, 1395,
1465, 1490, 1792, 1793.

The rest of these were already right and only lacked a tagged test. Two notes were wrong: #634 is
about VRChat's own `--affinity`, not an option of VRCX, and #341 is about the VRChat path override,
not the installer.

## Open issues

| Issue | State in VRCXD |
| --- | --- |
| #325 voices | Fixed, above. No 32-bit voice was installed here to listen to: the test shows that both the 64-bit and the 32-bit PowerShell are asked |
| #1361 registry backup on Linux | Not affected: the agent reads the prefix's `user.reg` and runs no Wine. Tested |
| #1707 crash relaunch on Linux | Fixed, above |
| #1958 app launcher with a streamed headset | Fixed, above. Tested with a made-up game state, not with a headset |
| #1960 OpenSSL 4 on Fedora | Not affected: the agent uses rustls. A test keeps OpenSSL out of `Cargo.lock` |
| #1989 two VRChat clients | Yes: both logs are followed live and the server keeps the account, instance and players of each apart (tested). Desktop actions, Discord, the pipe and the overlay follow one client. The PC can prefer a running account and opt into desktop toasts for the others. |
| #1545 wrist overlay outside SteamVR | Linux has opt-in OpenXR support for compatible runtimes. Monado passed the simulated headset and controller test. WiVRn and physical hardware are unverified. Windows requires SteamVR. Notifications can also reach WayVR. |
| #1883 AppStream metadata | Not applicable: there is no Linux package |
| #1987 Alt+Tab, #1921 blank screen, #1705 memory leak, #1686 slow on macOS | Not applicable: the original's window and browser shell |

## Exclusions that stay

- **Packaging, 193 left.** The original's installer, AppImage, Wine script, CEF or Electron shell,
  repository and CI. #320 (a failed update) is close to the agent's swap, which leaves the binary in
  place when it fails; no test covers that whole path, so it is not claimed.
- **Overlay, 16 left.** #433, #668, #794, #944, #957, #963, #968, #970, #979, #1426, #1466 and #1506
  are about the GPU use of the CEF overlay; the agent draws on the CPU. #67 and #502 are faults of
  single releases.
- **Desktop, 28 left.** Windows, focus, data folders and .NET code of the original. #553, #554, #556
  and #558 are about its local world persistence server, which was not found in `legacy/Dotnet`.

Some of these need a decision or work in another part:

- #50 and #96 now have agent tests for status badge colours and the minimal icon mode.
  The server includes the status and kind alongside the original text for older agents.
- #11 now has a server test for friend and moderation messages on the SteamVR channel.
- #8 is now classified as obsolete because its log trigger is gone.
- #702: an empty player list because the running game was not seen. The test for #1474 now also carries #702 and covers the
  same fault on Linux.

## Checks

`cargo clippy --all-targets --locked -- -D warnings` and the agent's tests pass on Windows and, in a
`rust:1.98-slim` container, on Linux. That image has no `kill`, which the agent uses to end
processes; one existing test fails there until `procps` is installed.
