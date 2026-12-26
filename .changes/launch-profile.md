---
kind: added
---
Choose the VRChat profile that launches use in the launch options

## Release Note
Choose which VRChat profile to launch
Launch Options has a VRChat Profile field. Each VRChat profile keeps its own login, so launching from an account can open the game signed in to that account.
- The choice is kept per account in the browser, and replaces a `--profile` in the launch arguments kept on your PC. Leave it empty to use those arguments as they are.
- It needs the VRCXD agent of this version on the PC. An older agent refuses the launch instead of starting the wrong profile.
- A relaunch after a crash still comes back in the profile the crashed game ran in.
