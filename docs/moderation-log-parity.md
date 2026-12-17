# Moderation logs

Source review at `13db0f73` against the bundled VRCX. Player moderations
and group audit logs have different refresh and export rules. The checks
below are proposed regression cases. No live account was used.

## 1. Match the activity gate on periodic player refresh

VRCX refreshes at login and on demand. The hourly update also requires
`last_activity` within the past hour (`legacy/src/stores/updateLoop.js:73–82`).
`legacy/src/coordinators/moderationCoordinator.js` skips overlapping loads
and refreshes the player and avatar lists together.

VRCXD starts a full sync at login (`server/Common/Features/Accounts/AccountLogin.cs`).
`server/API/Jobs/FullSyncJob.cs` runs at minute seven every hour for every
live account. In `server/Common/Services/Sync/AccountSyncService.cs:453–459`
the player moderation step has no activity gate. Avatar moderations are
read separately when opening an avatar (`server/API/Controller/Avatars/AvatarActions.cs:59`).

Check the freshness of stored account activity before gating the periodic
player step. Keep login and manual refresh available. Pin active, inactive,
missing and exactly one-hour-old activity in `VrchatRequestBudgetTests`.
Do not add a polling timer or extra avatar calls to the page.

## 2. Keep an open player table and profile cache current

The original's `legacy/src/stores/moderation.js` updates the same rows the
page renders. `client/src/routes/moderation/+page.svelte` loads on account
change, refreshes manually and handles its own deletions. A background
sync or a block from another tab can leave this table stale. The separate
one-minute cache in `client/src/lib/people/player-moderations.ts` also
accepts a late GET after `forgetPlayerModerations()` invalidates it.

Guard cache writes by the active request. For live updates, seek approval
for a shared moderation topic using `ModerationQueries.ModerationsAsync`.
Cover sync, block, unblock, clear-by-type and account switches. Check a
delayed response after invalidation and verify that a second tab updates
without asking VRChat. Manual refresh and clear should stay tied to the
account that started them, including errors and follow-up reads.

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
