# Moderation logs

Source review at `13db0f73` against the bundled VRCX. Player moderations
and group audit logs have different refresh and export rules. The checks
below are proposed regression cases. No live account was used.

## 1. Match the activity gate on periodic player refresh

VRCX refreshes at login and on demand. The hourly update also requires
`last_activity` within the past hour (`legacy/src/stores/updateLoop.js:73-82`).
VRCXD checks the profile already read during that full sync. If a later
friends page fails, the hourly check still uses that profile's activity.
The database retains omitted fields, so using its last known value could
mistake absent activity for recent activity. Login and manual refresh
still work without activity. `VrchatRequestBudgetTests` covers active,
inactive, missing and one-hour-old activity.

## 2. Keep an open player table and profile cache current

Moderation writes invalidate the shared profile cache and notify open
tables in the same browser using BroadcastChannel. Only an account ID
crosses tabs. The table reads the stored server list on changes, focus
and reconnect. Clear and individual delete use the server's updated
mirror, leaving the VRChat list request to explicit refresh. Late reads
cannot refill an invalidated cache, and a stale action cannot refresh or
report errors on another account. See `log-refresh.test.ts`.

A continuously focused tab still needs manual refresh to see background
syncs or edits from another browser before it refocuses or reconnects.
Immediate delivery across devices would require an approved moderation
topic using `ModerationQueries.ModerationsAsync`. No polling was added.

## 3. Preserve filters and test the group CSV

The player table matches `legacy/src/views/Moderation/Moderation.vue:164–189`.
Both use eight types, exact case-insensitive type matching, trimmed
substring search over source and target names, and the persisted
`VRCX_playerModerationTableFilters`. Test mute against unmute and muteChat,
the two name columns and filter restoration. Use the existing
`view_moderation_*` messages for the clear warning, confirmation, refresh
and filter controls. Neither player page offers CSV export.

Group audit logs have their own export. Both clients fetch up to 50 pages
of 100, deduplicate by ID and reject stale loads. Type selection applies
on refresh. Date, actor and target changes reload, and description search
only narrows visible rows. See `legacy/src/components/dialogs/GroupDialog/useGroupModerationData.js:503`
and `client/src/lib/groups/group-moderation.svelte.ts:437`.

For upstream #1088, test `client/src/lib/components/group-moderation/csv-export-dialog.svelte`
through the Logs tab. Like `GroupMemberModerationExportDialog.vue`, it
exports all loaded rows even during description search. Verify column
order, toggling a column off and on, quoted commas and newlines, JSON
data and clipboard contents. The header is
`created_at,eventType,actorDisplayName,description,data`. Existing #1963
tests cover loading and filters.
