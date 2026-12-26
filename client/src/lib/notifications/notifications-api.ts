import { accountPath, api, ApiError, type PagedResult } from '#lib/api/client.js';
import type { Notification } from '#lib/api/types.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { inviteToLocation } from '#lib/people/invites-api.js';
import { toast } from 'svelte-sonner';
import { m } from '#lib/paraglide/messages.js';
import { toastError } from '#lib/helpers/feedback.js';
import { isNotificationExpired, type NotificationResponse } from './notification-meta.js';

// The notifications list as REST serves it, in one place so pages and components do not ask for
// it themselves (architecture.test.ts). The account's newest notifications are not read here:
// they come from the notifications topic through notificationCenter. What is left for REST is
// the log behind them, which the topic does not carry, and the actions on one notification that
// the notification center and the Notifications page share. What an action changes comes back
// as the topic's delta.

/** The server's page size limit for the list. */
const PAGE_SIZE = 500;

/** The account's notification log, hidden rows included, newest first, at most `max` rows: the Notifications page's table. */
export async function loadNotificationLog(account: string, max: number): Promise<Notification[]> {
	const all: Notification[] = [];
	for (let pageNumber = 1; all.length < max; pageNumber++) {
		const page = await api.get<PagedResult<Notification>>(accountPath(account, '/notifications'), { page: pageNumber, pageSize: PAGE_SIZE, includeHidden: true });
		all.push(...page.items);
		if (pageNumber >= page.totalPages || page.items.length === 0) break;
	}
	return all.slice(0, max);
}

function checkActive(n: Notification) {
	if (isNotificationExpired(n)) throw new Error(m.dialog_info_push_expired());
}

const notificationPath = (n: Notification, action = '') => {
	if (action) checkActive(n);
	return ownPath(`/notifications/${encodeURIComponent(n.id)}${action}`);
};

/** Accept a friend request. */
export const acceptNotification = (n: Notification): Promise<unknown> => api.post(notificationPath(n, '/accept'), {});

/** Decline: the notification is hidden, as the original's hideNotification. */
export const hideNotification = (n: Notification): Promise<unknown> => api.post(notificationPath(n, '/hide'), {});

/** Take the notification out of the log; the database keeps it. */
export const deleteNotification = (n: Notification): Promise<unknown> => api.delete(notificationPath(n));

/**
 * Take several notifications out of the log, one after the other. Only the server's log changes:
 * nothing is sent to VRChat. One that is already gone counts as deleted; any other failure stops
 * the rest and is thrown. Switching accounts stops it too, since the rows are the old account's.
 */
export async function deleteNotifications(rows: Notification[], ondeleted: (row: Notification) => void): Promise<void> {
	const account = ownPath();
	for (const row of rows) {
		if (ownPath() !== account) return;
		try {
			await deleteNotification(row);
		} catch (err) {
			if (ApiError.from(err).status !== 404) throw err;
		}
		if (ownPath() !== account) return;
		ondeleted(row);
	}
}

/** Answer with one of the responses VRChat lists on the notification. */
export const respondToNotification = (n: Notification, response: NotificationResponse): Promise<unknown> =>
	api.post(notificationPath(n, '/respond'), { responseType: response.type, responseData: response.data });

/** Ask the server to read the account's notifications from VRChat again. */
export const refreshNotifications = (): Promise<unknown> => api.post(ownPath('/notifications/refresh'), {});

/**
 * The original's Invite on an invite request: invite the sender to where you are, then hide the
 * request. Nothing is sent without a location or a sender.
 */
export async function inviteAndHide(n: Notification, location: string | null | undefined): Promise<void> {
	if (!location || !n.senderUserId) return;
	const hide = notificationPath(n, '/hide');
	await inviteToLocation(n.senderUserId, location);
	try {
		await api.post(hide, {});
	} catch {
		offerHideRetry(n, hide);
	}
}

// Keep the original account path even if the account changes while sending.
function offerHideRetry(n: Notification, hide: string) {
	toast.warning(m.notification_sent_hide_failed(), {
		action: {
			label: m.notification_retry_hide(),
			onClick: () => {
				if (!isNotificationExpired(n) && notificationPath(n, '/hide') === hide) void api.post(hide, {}).catch(toastError);
			}
		}
	});
}

export async function replyToInvite(n: Notification, slot: number, photo: Blob | null) {
	const path = notificationPath(n, '/invite-response');
	const hide = notificationPath(n, '/hide');
	let reply: { hidden: boolean } | undefined;
	if (photo) {
		const form = new FormData();
		form.append('image', photo, 'image.png');
		form.append('responseSlot', String(slot));
		reply = await api.upload(`${path}/photo`, form);
	} else {
		reply = await api.post(path, { responseSlot: slot });
	}
	if (reply?.hidden === false) offerHideRetry(n, hide);
}
