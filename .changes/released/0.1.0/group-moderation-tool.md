---
kind: added
---
Add the Group Moderation tool, audit log date and user filters, a row menu in the moderation tables, cancelling a group transfer and pausing a member load

## Release Note
Group moderation catches up with VRCX
Tools has a new Group Moderation entry: the groups you can moderate, a search box, and for each group whose invites you manage the number of pending join requests ("100+" beyond a hundred). The count opens the group's moderation on Invites > Join, and so does the new Open moderation button on a join request notification. The moderation Logs tab can be narrowed to a date range (the audit log goes back about six months) and to one user; right-clicking a member, a ban or a join request offers Group History, which shows that user's log entries, and Report User. The owner of a group with a pending transfer can cancel it from the group's menu. While all members load, in the group's Members tab and in moderation, the refresh button is a pause, and pressing it again goes on from where it stopped.
- Upstream #1963, b83d03cb, d4a842bb, af602379.
- The tool reads your groups and permissions from VRChat each time it opens, and one page of join requests per group.
