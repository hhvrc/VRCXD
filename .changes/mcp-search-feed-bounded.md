---
kind: changed
---
Require a user, a lower time bound or `allHistory=true` for the MCP tool `search_feed`

## Release Note
MCP: `search_feed` needs a bound
`search_feed` used to read the whole feed history when called without a period. It now needs one of `user`, a lower time bound (`timeWindow` such as `7d`, or `from`) or `allHistory=true`, and fails with that message otherwise.

## Notices
- warning: **`search_feed` without a bound now fails.** An assistant that called it with only `types` or `search` gets an error that names the arguments to add. Pass `timeWindow`, `from` or `user`, or `allHistory=true` to search everything on purpose.
