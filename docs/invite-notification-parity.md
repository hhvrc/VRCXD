# Invite and notification parity

This source review compares the Notifications page and sidebar bell with the
checked-in VRCX client. It covers user actions and list filters. Delivery to
toasts, overlays and webhooks is outside this review. The cases below are
proposed tests. No live VRChat requests were made.

## Implementation update

Sections 1 through 3 are implemented. The broader page search and the
shared upstream behavior in section 4 remain unchanged.

## 1. Separate a sent reply from a failed hide

VRCX reports a successful reply as soon as the send succeeds. It starts hiding
the original notification separately in
[SendInviteResponseConfirmDialog.vue](../legacy/src/views/Notifications/dialogs/SendInviteResponseConfirmDialog.vue#L54).
VRCXD awaits both operations in
[SendInviteResponseAsync](../server/Common/Features/Notifications/NotificationActions.cs#L152)
and [SendInviteResponsePhoto](../server/API/Controller/Users/InvitePhotos.cs#L80).
If VRChat accepts the message and rejects the hide, the whole request fails.
The [message picker](../client/src/lib/components/invite/invite-message-dialog.svelte)
stays open with an error. Retrying can send the same reply twice. Accepting an
invite request has the same two-step risk in
[inviteAndHide](../client/src/lib/notifications/notifications-api.ts).

Preserve a successful send and report a failed hide separately. Close the
send dialog and allow retrying only the hide. In integration tests, accept a
plain reply and a photo reply, then fail the hide. Assert one send per case
and verify the local row reflects whether hiding succeeded. Test the same
sequence for inviting the requester and verify that a failed send never hides.

## 2. Keep seen acknowledgements tied to the account and result

[NotificationItem.vue](../legacy/src/views/Sidebar/components/NotificationItem.vue#L511)
queues an item when it leaves the view. The original
[see queue](../legacy/src/stores/notification/index.js#L435) applies success
after the request and locally expires a failed v2 item. VRCXD's
[bell](../client/src/lib/components/sidebar/notification-center.svelte#L75)
collects every unseen item in each visited tab until the sheet closes.
[flushSeen](../client/src/lib/notifications/notification-center.svelte.ts#L65)
swallows every error and marks the whole batch seen in the bell alone. A later
topic update can bring the unread dot back. The pending IDs also survive
`start()` changing accounts. A flush uses the current owner, and a previous
flush can finish against the new owner's rows. The server
[looks up the row by owner](../server/Common/Features/Notifications/NotificationActions.cs#L63),
so this is a client state and request routing risk.

Flush on leaving a tab or closing the sheet, scope the queue to the originating
account, and let confirmed topic updates drive both lists. Keep the existing
server retry policy. Test a tab switch, a mixed success and failure batch, an
account switch before closing, and a delayed completion after switching. Assert
the destination account and visible seen state for each ID.

## 3. Recheck expiration as time passes

The [bell store](../client/src/lib/notifications/notification-center.svelte.ts#L24)
advances its clock only on a live topic update. During a quiet session, opening
the bell can still show actions for an expired invite and recent items older
than 24 hours. An invite that expires after it was shown stays queued for
marking seen. VRCX checks expiry again on item unmount. The
[page](../client/src/routes/notification/+page.svelte#L68) already ticks every
minute, leaving a smaller window for stale actions.

Refresh the bell clock on open and while visible. Use the shared
[expiry predicate](../client/src/lib/notifications/notification-meta.ts#L202)
with current time before confirming an action or flushing a queued item.
With fake time and no deltas, cross the exact expiry and 24-hour boundaries.
Check the action disappears, a stale confirmation sends nothing, closing skips
the expired ID, and the old seen row leaves Recent.

## 4. Preserve the current filters and pin the differences

The [original picker](../legacy/src/views/Notifications/Notification.vue#L25)
and [ported picker](../client/src/lib/notifications/notification-meta.ts#L31)
list the same 25 types in the same order. Both persist
`VRCX_notificationTableFilters`. The [navigation dot](../client/src/lib/nav/nav-dots.ts#L30)
checks incoming types separately from the bell's unread count.
The [original page search](../legacy/src/stores/notification/index.js#L80)
uses sender and message. The [ported page](../client/src/routes/notification/+page.svelte#L74)
also matches title and raw type and trims the query. Keep this broader search
unless strict matching is desired. Test a title-only match, an excluded type
with matching text, and clearing the type filter.

Two other behaviors match upstream. An event link opens the group in
[both clients](../legacy/src/stores/notification/index.js#L1471), as implemented
by [linkHref](../client/src/lib/notifications/notification-meta.ts#L144).
Both [VRCX](../legacy/src/views/Notifications/columns.jsx) and
[VRCXD](../client/src/routes/notification/+page.svelte#L280) render two delete
controls for an active incoming `group.queueReady` row. Removing the duplicate
would be a usability improvement. Test that one log deletion remains available
after expiry and that deleting the log does not decline the notification.
