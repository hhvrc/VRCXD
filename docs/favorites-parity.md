# Favorites parity audit

Source review at `0287a756` against the bundled VRCX. The cases below are proposed
regression tests. No live account operations were performed. Client references below
are relative to `client/src/lib`, upstream references to `legacy/src`.

## Implementation update

The six findings below describe the original review. The fixes retain the local
groups on search cards, open the group picker for ambiguous deletes, keep only
failed or unprocessed selections on retry and open New Instance in place.
The server records the order of each complete favorites list and any public
username supplied by user or friend responses. Until the next sync, a new
favorite sorts ahead of known positions. Search shows local matches first.
See `favorites-actions.test.ts`, `favorite-cards.test.ts`, `FavoriteTests`
and `StoreTests` for regression coverage.

## Fix first

1. **Delete from search can remove a VRChat favorite instead of a local copy.**
   All three kinds share this path. In `people/favorite-cards.ts`, `localCard` drops
   the local group name and `searchCards` keeps the first match per target. Both menus
   in `components/favorites/favorites-view.svelte` call `removeOne`, which uses the
   selected sidebar group. With a remote group or avatar history selected it sends
   the remote DELETE even when the menu says Delete for a local match. An unrelated
   local group can also receive the request. Upstream keeps local removal separate
   from remote removal in `views/Favorites/components/FavoritesWorldItem.vue`,
   `handleDeleteFavorite`. Preserve group membership on search results. For ambiguous
   matches, route through Edit Favorite or ask which group to remove.
   Test both menus with one target in two local groups and one remote group, starting
   from each kind of sidebar selection. Assert the exact request and untouched copies.

2. **World New Instance opens world details.** In `favorites-view.svelte`,
   `cardMenu` navigates to the same world URL as `openCard`. Upstream
   `FavoritesWorldItem.vue` sets the dialog location in `handleNewInstance`.
   Use `instanceDialogs.newInstance = { worldId: card.id }` as in
   `components/details/world-details.svelte`. Test both menus from local and
   remote groups. Check the world, cancel without creating an instance and verify
   the group is still visible.

3. **Bulk selection survives partial failure.** In `favorites-view.svelte`,
   `bulkUnfavorite` clears selection only after the loop completes. If the second
   DELETE fails, `act` reloads the list but the first ID remains selected and will
   be sent again on retry. Upstream `stores/favorite.js` uses `syncFavoriteSelection`
   to discard unavailable IDs. Intersect selection with current group membership
   after reload and capture the group when confirming. Test three selected cards,
   fail the second deletion, then check the retry count and IDs for local and
   remote groups. Preserve selections when cards merely scroll out of view.

## Ordering and search

4. **Date sort loses VRChat order for friends, worlds and avatars.** Upstream
   `coordinators/favoriteCoordinator.js` collects IDs in page order and
   `stores/favorite.js` uses `compareByFavoriteSortOrder`. The port sorts by
   `createdAt` in `people/favorite-cards.ts`. This is `FirstSeenAt` in
   `server/Common/Features/Favorites/FavoriteQueries.cs`. New favorites in one
   refresh share a timestamp in `server/Common/Services/Ingestion/VrchatStore.cs`.
   Preserve the existing refresh's order without extra requests. Test equal
   timestamps across pages and a subsequent reorder of already known IDs.

5. **Friend search misses usernames.** Upstream `views/Favorites/FavoritesFriend.vue`
   searches remote friends by display name or username in `doSearchFriendFavorites`.
   The port searches target and author names. The friend projection supplies no
   username. Test a username distinct from the display name, mixed case and the
   three-character threshold. Use only available stored data. The port also
   searches local friends, a useful extension to retain.

6. **World and avatar search reorder local matches.** Upstream
   `views/Favorites/FavoritesWorld.vue` and `FavoritesAvatar.vue` collect local
   results before remote results and retain that order. The port deduplicates
   local matches first but then sorts the combined results. Decide whether to
   preserve this difference. Test a local Zebra and a remote Alpha matching the
   same author plus a duplicate target. Keep existing world author-tag coverage
   in `__tests__/favorite-cards.test.ts`.

The port additionally allows local avatar and world bulk removal. Upstream
restricts avatar edit mode to remote groups and the world card checkbox to
remote items. Keep the extension if the local-only request tests pass. Remote
Copy already opens the matching import dialog with one ID per line for all
three kinds.
