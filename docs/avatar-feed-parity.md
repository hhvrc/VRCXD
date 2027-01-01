# Avatar changes in the feed

Source review at `13db0f73` against the bundled VRCX. Paths below start at
`legacy/src`, `client/src` or `server/Common`. The regression cases are
proposals. No live accounts or remote providers were queried.

The feed now fills gaps from stored avatar images in bulk. Search matches
recovered current names and owners before paging. Clicking an unresolved
picture can consult external providers only after you enable automatic
lookup in **Settings → Integrations**. Manual searches remain available.
Listing the feed never queries providers.

## 1. Recover missing names on imported rows

An expanded imported change can show the previous picture with “Unknown
Avatar”. VRCX persists both pictures but only the current owner and name
in `services/database/feed.js:298–307`. The port preserves those fields in
`Features/LegacyImport/LegacyImporter.Feeds.cs:175–201`. VRCX then resolves
the image when the owner hint is missing in `components/AvatarInfo.vue`.
The port's `lib/components/details/avatar-info.svelte` requires an owner
to display a name and defaults to `resolve = false`. All three call sites
in `routes/feed/+page.svelte:449–506` leave that default in place.

Use a known avatar or stored image match to fill missing hints in bulk.
For unresolved pictures, allow an explicit lookup to update the displayed
name and lock. Avoid switching on automatic lookup for every row. The
current lookup can fetch a file and refresh the account's entire upload
list in `Features/Avatars/OwnAvatars.cs:229–265`. Keep historical names
when present. A freshly recorded change already captures both sides in
`Services/Ingestion/VrchatStore.cs:374–398`.

For upstream #45, test an imported row with only a previous thumbnail and
no previous hints, a known name, a custom icon and an unresolved file.
Check the lock appears only when the author is the wearer. Assert no
VRChat calls while listing the feed and bounded SQL reads for a batch.

## 2. Complete the click lookup before opening an author

Clicking a name already opens a known avatar. For a cache miss VRCX also
checks enabled providers by file ID, then checks the author's results for
an exact image file ID in `coordinators/avatarCoordinator.js:341–359,
514–570`. VRCXD's `lib/content/avatar-lookup.ts` proceeds from the server
lookup straight to the author or a warning. An avatar available only in
a configured database therefore never opens from this path.

On explicit click, preserve the local and own-upload paths first. Reuse
the provider preference and list from `lib/components/details/user/user-tabs.svelte.ts:251–260`.
The existing `Features/Search/AvatarDatabaseSearch.cs:27–45` handles name
and author queries returning arrays. Direct file lookup needs a separate
object response. Match the exact file ID, stop on the first valid hit and
retain the author or private-avatar warning on a miss.

For upstream #79, extend `avatar-lookup.test.ts` and exercise the feed
buttons in Playwright. Use different previous and current IDs. Check
local hits and disabled providers send no external requests, a failed
provider allows the next one, and a late result after an account switch
cannot open a dialog. Use fake providers throughout.

## 3. Pin thumbnail and viewer behavior

The previous and current URLs are already separate in
`Features/Feed/FeedService.cs:347–349`, `Features/Feed/FeedTopic.cs:129–135`
and `lib/live/topics/feed.ts:39–46`. Both expanded cards use their own
thumbnail and pass the matching full image to the viewer, as in
`views/Feed/columns.jsx:91–139`. New banner and icon events may legitimately
use the same URL for both sizes, as in `coordinators/userEventCoordinator.js`.
The dashboard prints the current name in both clients.

For upstream #908, use four distinct URLs in a feed fixture. Verify the
two thumbnail sources and both full images independently. VRCXD uses
the explicit keyboard-accessible **View full image** button in
`lib/components/common/viewable-image.svelte` where VRCX uses an image
click. Preserve this intentional control. The name button should open
details without opening the viewer or toggling the expanded row.
