---
kind: added
---
Add status rules: change your status, its description and the answering of invite requests by time of day and by where you are and who is there

## Release Note
Status automation by rules
Tools, Auto Change Status has a second way to decide your status besides Alone / Company: rules. A time rule holds in a window of the day on the weekdays you pick, in your own time zone. A context rule asks whether VRChat is running, whether you are in an instance, its type and group, how many players and friends are there, whether a certain friend or a friend from a favorite group is there, and whether the world is one of your favorites. The first matching rule sets the status, the description and whether invite requests are answered; later rules fill in what is left. A preview shows which rule applies right now and why the others do not.
- The server applies the rules with no page open. When no rule applies any more, the status you had before comes back; a status you pick yourself in the meantime is kept.
- Context rules are asked before time rules unless you turn that around.
- The Alone / Company settings keep working as they were until you choose Rules, and again when you switch back.
