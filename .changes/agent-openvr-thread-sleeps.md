---
kind: changed
---
Let the agent's OpenVR thread sleep while SteamVR is not wanted

## Release Note
The agent no longer wakes ten times a second while OpenVR is off
Its OpenVR thread used to wake every 100 ms and read its settings file every 2 seconds even with
VRChat and SteamVR closed. It now sleeps until the settings or the game change.
- The agent's settings (`agent-settings.json`) are read once at start and then taken from what the
  web client sends; a hand edit of that file takes effect at the next start.
