---
kind: changed
---
Relaunch a crashed VRChat with the arguments it was started with, show them in the launch options, and tell desktop mode from `--no-vr`

## Release Note
Crash relaunch keeps the game's launch arguments
When VRChat crashes and relaunch after crash is on, the agent starts it again with the arguments the crashed game was started with, read from its process on the PC, in place of the agent's own launch arguments and the VR or desktop choice. The launch options dialog shows what VRChat was last started with, and the Launch dialog has a button that opens it.
- A VRChat started with `--no-vr` counts as desktop mode even when the agent started after the game did.
- The agent does not start a launch.exe from a network share.
- The server still sends no arguments to the PC; it is only told them, to show them.
