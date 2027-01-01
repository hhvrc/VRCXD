---
kind: added
---
Add social aggregates to the API: time spent with people, fading friends, best time to play, own activity and streaks, invite and change counts, recall, companions and friend circles

## Release Note
Social aggregates in the API
The server answers questions over a period from what it already stores, under `/1/accounts/{id}/social/`: who you spent the most time with (and the people who are not friends you keep running into), friends you see less of than before, when your friends are online by hour of the week, one friend's activity pattern, your own playtime, top worlds and streaks, invites and profile changes per user, finding someone you met by name, world, time and who else was there, who someone usually comes with, and friend circles.
- Every route takes a period (`window=30d`, `this week`, `last month`, `2026-10`, or `from`/`to`) and `utcOffsetMinutes` for local hours, weekdays and days.
- Time with others is the overlap of both stays in the same instance, from the game log of the account's own PC; friends online comes from recorded presence; friend circles from the stored mutual-friend links. Nothing asks VRChat.
- Every answer carries a `summary` sentence and `caveats` that say what the stored data cannot know.
