# Group dialog parity

Source review of VRCXD at `0980ad1e` against the bundled VRCX. Client paths
start in `client/src/lib/`. Upstream paths start in `legacy/src/`, with Vue
files and composables under `components/dialogs/GroupDialog/`. The cases
below are proposed tests. This review did not exercise a live account.

## Implementation update

The current instance roster, partial moderation results and localized
controls below are now implemented. The membership and role safeguards
remain unchanged.

## 1. Use the game's friend list in the current group instance

Upstream `stores/instance.js:916–975` uses the game log's friend list when
the account is in this group and the player list is populated. It skips
stale presence reports for the current instance and handles traveling
friends separately. In `components/group/group-info-tab.svelte:59–99`,
the rows, friend count and friend IDs passed to the actions all depend on
exact matches against sidebar locations. A friend already in the room
can be missing while another who just left still appears.

Build the room roster once in `groups/group-rooms.ts`. Use the existing
`live/topics/current-instance.ts` player IDs and `isFriend` for the matching
active room. Keep the sidebar fallback for an empty player list and other
rooms. Preserve the separate account row and the deterministic tie break.
No extra VRChat reads are needed.

Extend `__tests__/group-rooms.test.ts` with a stale friend, a present friend
whose sidebar location is private, a nonfriend and the account. Assert the
rows, friend IDs and count together. Cover traveling, an empty snapshot,
leaving the room and switching to another group.

## 2. Report partial moderation batches accurately

This is a shared upstream bug. Both `useGroupBatchOperations.js:31–60` and
`groups/group-moderation.svelte.ts:560–589` treat cancellation as a loop
exit with the success flag intact. They also skip the account for some
actions while still reporting the original selection size. Canceling after
one successful ban out of ten can therefore report ten bans.

Track completed actions and cancellation separately. Extend the cancellation
case in `__tests__/group-moderation.test.ts:337` to check the toast as well
as the calls. Cover self only, mixed selection, failure and full success.
Keep the in-flight request and stop before the next one.

## 3. Use the existing localized labels

- **Roles.** `GroupRolesDialog.vue:5–10` switches between translated view
  and manage titles. `components/group/group-roles.svelte:91` uses English
  literals. Use `dialog_group_roles_view_header` and `dialog_group_roles_header`.
- **Posts.** `GroupDialogPostsTab.vue:5–11` uses the post count and search
  messages. `components/group/group-posts-tab.svelte:40–41` hardcodes the
  count label and uses member search. Use `dialog_group_posts_posts_count`
  and `dialog_group_posts_search_placeholder`.
- **Moderation.** `GroupModerationBulkActions.vue:133–143` translates progress.
  `components/group-moderation/bulk-actions.svelte:42–123` hardcodes progress,
  borrows selection and role labels from other dialogs and names both
  selection removal controls “Delete”. Use the moderation messages and
  distinguish clearing the selection from removing one selected user.

Render each state with distinct translated messages. Check both role titles,
the total post count while filtering, progress during a pending action and
the accessible names of both selection controls.

## Membership and role safeguards

No missing membership transition surfaced in the reviewed branches.
`GroupDialog.vue:96–174,356,925–931` and
`components/details/group-details.svelte:188–268` with
`groups/group-details.svelte.ts:74–83,231–236` distinguish requested and
invited membership, user blocking, and a join that returns a request.
Preserve these distinctions in `__tests__/group-details.test.ts` when
changing membership. Exercise a join returning `requested`, then a refresh
returning `member`, and verify the available actions after each response.

The locked-role reorder guard is already present in both
`GroupRolesDialog.vue:621` and `components/group/group-roles.svelte:278–293`.
When touching roles, test dragging an editable role across a locked one
and assert that the order stays unchanged and no PUT is sent.
