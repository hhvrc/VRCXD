# User, world and avatar dialog parity

Source review of VRCXD at `5ac5545a` and its bundled VRCX. These are proposed
changes and regression cases. The review did not use live accounts. Client
paths below start in `client/src/lib`, upstream paths in `legacy/src`.

## Implementation update

All seven findings below have been addressed. Avatar badges use playable
package variants and show the last impostor version when available. The
user dialog searches all visible Favorite Worlds lists locally and starts
the Worlds tab with the latest updates first. Play Time and Join Count
open previous instances. The server uses the same visit deduplication for
self playtime as it does for Activity.

Each world room can refresh its own live data. The history shortcut uses
the existing seven-day join marker, with no extra request to decide when
to show it. Activity charts use the selected language and keep weekday
labels aligned with their data when the first day of the week changes.

The rest of this document records the original findings and test cases.

## Fix first

1. **An impostor can make an avatar look playable on a platform.**
   In `components/details/avatar-details.svelte`, `hasPlatform` accepts any
   package for the platform or a performance rating. The original's
   `coordinators/avatarCoordinator.js` calls `getAvailablePlatforms` in
   `shared/utils/platformUtils.js`, which skips variants other than standard,
   security and unspecified. Use the existing `availablePlatforms` in
   `details.ts` when the live packages arrive. Preserve the provisional
   rating badges while the stored avatar has no package data. Extend
   `client/e2e/platform-badges.test.ts` with a PC standard build, an Android
   impostor and an iOS security build. Only PC and iOS should be marked
   playable, even if a stale Android rating exists.
2. **A user's Favorite Worlds tab cannot search across lists.**
   `components/dialogs/UserDialog/UserDialogFavoriteWorldsTab.vue` flattens
   the visible lists for a nonempty, trimmed, case-insensitive name search.
   `components/details/user/user-favorite-worlds-tab.svelte` renders just
   the selected list. Filter the lists already returned by
   `UserTabs.loadFavorites`. Test a match in a different list, clearing the
   search back to the original list, and switching users. Assert no extra
   VRChat reads and no results carried over from the previous profile.
3. **The Worlds tab opens in reverse alphabetical order.**
   `stores/user.js` defaults to updated, descending, as does the port's
   `VrchatApiClient.GetWorldsByAuthorAsync`. The client then reorders the
   response by name descending in `components/details/user/user-tabs.svelte.ts`.
   Default to updated descending and keep manual sort choices. Test with
   a newer Alpha and an older Zebra, including the ascending toggle.

## Navigation

4. **Individual world instances lack refresh and visit history shortcuts.**
   `components/dialogs/WorldDialog/WorldDialogInstancesTab.vue` supplies
   refresh for each room and history when the location has past joins.
   `components/details/world-details.svelte` offers world-wide history.
   Its `InstanceActions` offers launch and invite, and its `InstanceInfo`
   leaves `showRefresh` off. Reuse the existing refresh action. Determine
   visit availability for all rooms together from stored data. Test two
   rooms in one world with visits to only one, then verify one refresh
   requests just the chosen location and history excludes the other room.
5. **User info omits self play time and the join-count shortcut.**
   `components/dialogs/UserDialog/UserDialogInfoTab.vue` opens previous
   instances from Play Time on self and Join Count on another user.
   `components/details/user/user-info-tab.svelte` hides the row for self
   and renders a plain join count for others. The parent already owns
   `previousOpen`. Reuse it and check self totals against deduplicated own
   visits. Test self, another user and zero visits, including keyboard use.

## Display details

6. **The impostor badge omits the version.** The original avatar coordinator
   takes `impostorizerVersion` from the last impostor package. The server
   model already exposes it in `server/Vrchat/Models/Content.cs`. The client
   `AvatarPackage` in `avatars/avatar-details.svelte.ts` omits it and the
   dialog displays only a boolean badge. Test two versions and a missing
   version. Reuse the existing avatar response.
7. **Activity text stays in English after a language change.** The original
   `UserDialogActivityTab.vue` uses translated day names, event counts,
   minutes, visit counts and the overlap chart reply. In
   `components/details/user-activity-tab.svelte` these are literals.
   Use the existing messages and verify that changing locale and the
   first weekday preserves the bucket under each tooltip.

The world dialog already filters platform variants. The user and world
menus already have previous-instance access. Keep these behaviors when
adding the more specific shortcuts above.
