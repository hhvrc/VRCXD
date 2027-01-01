---
kind: changed
---
Read the group link, language and role limits from VRChat's config

## Release Note
Group limits from VRChat
Edit Group's links and languages and the Roles dialog's New Role follow the limits in VRChat's config instead of a fixed 3, 3 and 50, which stay the defaults when the config has none.
- Upstream 0eff8ee2. GET groups/limits now also answers maxLinks, maxLanguages and maxRoles.
- The server checks an edit's links and languages against the config, reading it only for an edit past three, so an ordinary save sends no extra request to VRChat.
