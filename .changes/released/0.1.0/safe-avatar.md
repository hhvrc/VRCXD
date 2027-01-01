---
kind: added
---
Wear a chosen safe avatar when entering an instance that is not 18+

## Release Note
Safe avatar
Choose one avatar per account to be put on whenever your game enters an instance that is not age gated. Nothing changes in 18+ instances, and the avatar you wore before is not put back.
- It follows your own join in the game log of the PC that runs VRChat, so it needs the agent and the game log.
- It sends one request per instance entered, and none when the server knows the avatar is already on. A connection gap can hide a manual change, so the next join can select it again until the account refreshes.
