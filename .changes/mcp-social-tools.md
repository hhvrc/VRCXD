---
kind: added
---
Add MCP tools for the social aggregates, a `timeWindow` argument on every tool that takes a period, and user arguments that take a name

## Release Note
MCP: aggregate tools, named periods and names for users
- New read-only tools answer a question over a period in one call: `get_copresence_summary`, `get_fading_friends`, `get_best_time_to_play`, `get_friend_activity_pattern`, `get_my_activity`, `get_activity_timeline`, `get_activity_streaks`, `get_invite_history`, `get_friend_changes`, `recall_encounter`, `get_companions_of`, `get_friend_circles` and `summarize_social_period`. Their results carry a `summary` and `caveats`.
- Every tool that takes a period takes `timeWindow` (`7d`, `30d`, `this week`, `last month`, `2026`, `2026-10`) beside `from`/`to` and `days`, and `utcOffsetMinutes` for local hours, weekdays and days.
- `get_user`, `get_user_history`, `get_mutual_friends` and the new tools take a display name where they took a `usr_` id. A name that fits several users and gives no reason to pick one answers with `needsDisambiguation` and the candidates; results echo `resolvedUser`.
- `search_feed` returns `nextCursor`; passing it as `cursor` reads the next page without re-reading the ones before. `offset` still works.
