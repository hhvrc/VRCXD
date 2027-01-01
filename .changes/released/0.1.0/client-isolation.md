---
kind: fixed
---
Keep each account's Discord, settings and game actions apart when several play on one PC

## Release Note
Shared PCs follow the account that is playing
When another account takes over a PC, that PC now switches fully to it.
- Discord no longer keeps showing the account that played before, also after a lost connection.
- The agent gets the new account's settings (app launcher, cache, overlay, game log) right away instead of at its next start.
- Opening an instance goes to the PC the account plays on. While another account's VRChat runs there too, you get a self invite instead, so the wrong game never takes it.
- An account with its game log turned off no longer turns it off for the next one.
- After a crash of two clients, VRChat only starts again in the instance of the client that ended last, by that account's setting.
