---
kind: added
---
Add a per-account webhook that reports a lost VRChat session and its return

## Release Note
Hear about a lost VRChat session without a tab open
An account can have a webhook (Settings, System): a Discord webhook or any address that takes a JSON POST. The server posts there when VRChat ends the account's session and the automatic login does not bring it straight back, saying why and what to do, and again when the account is collected again. The account list shows when the session was lost, why, the automatic logins tried and the last webhook message.
- The address is stored encrypted, shown masked and never logged.
- Addresses must be https and public; `VRCX__WEBHOOKS__ALLOWPRIVATEADDRESSES=true` lets a receiver on the same machine or LAN in.
