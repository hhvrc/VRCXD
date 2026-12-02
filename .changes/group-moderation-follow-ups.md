---
kind: added
---
Add a moderator filter to the group audit log, Group History in Moderate Group, and every group instance for its instance managers

## Release Note
Group moderation follow-ups from VRCX
The moderation Logs tab can be narrowed to one moderator: pick them from the new Moderator menu, which lists the moderators in the loaded entries, or right-click an entry and choose Show Moderator Actions. Moderate Group, on a user's page, has a Group History button that opens the group's moderation on that user's log entries when you may view the audit log. If you manage a group's instances, the group's page lists every open instance of the group, not only the ones you can see yourself.
- Upstream #1964, #1965 and #1966 (PR #1967).
- The instance list comes from VRChat's moderation endpoint for the group, asked once per page open in place of the usual list.
