import { accountPath, api, ApiError, type PagedResult } from '#lib/api/client.js';
import type { Notification } from '#lib/api/types.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { inviteToLocation } from '#lib/people/invites-api.js';
import { toast } from 'svelte-sonner';
import { m } from '#lib/paraglide/messages.js';
import { toastError } from '#lib/helpers/feedback.js';
import { groupResponse, type BulkRequest } from './notification-log.js';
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

export type BulkOutcome = {
	total: number;
	done: number;
	/** Answered, expired or gone by the time their turn came, so nothing was sent. */
	skipped: number;
	failed: { row: Notification; message: string }[];
	/** Replies nobody confirmed or refused, which may have reached the other person. */
	uncertain: { row: Notification; message: string }[];
	/** Replies that were sent, but whose notification could not be hidden. They count as done. */
	unhidden: Notification[];
	/** Never tried: the run was stopped, or a failure ended it. */
	unsent: number;
};

/** The status VRChat refused a request with, which the server names in the problem's detail. */
const upstreamStatus = (err: ApiError) => Number(/ returned (\d{3})\b/.exec(err.problem?.detail ?? '')?.[1]);

/** Whether a failed request may have reached VRChat all the same: no answer came, or one that does not say it was refused. */
function mayHaveSent(err: ApiError): boolean {
	if (err.type !== 'Vrchat.Upstream') return err.status === 0 || err.status >= 500;
	const status = upstreamStatus(err);
	return !(status >= 400 && status < 500);
}

/**
 * Whether only this one row was refused: VRChat answered it with a 4xx (the server passes that on
 * as Vrchat.Upstream and names the status in the detail), or the server does not know the row. A
 * 429, an outage or a lost session would refuse the rest too, so sending them only adds requests.
 */
function refusedAlone(err: ApiError): boolean {
	if (err.type === 'Notification.NotFound') return true;
	if (err.type !== 'Vrchat.Upstream') return false;
	const status = upstreamStatus(err);
	return status >= 400 && status < 500 && status !== 429;
}

/** The one request a row of a bulk run gets. Only a reply answers whether its notification was hidden. */
function bulkSend(request: BulkRequest, row: Notification): Promise<unknown> {
	if (request === 'accept') return acceptNotification(row);
	if (request === 'decline') return hideNotification(row);
	if ('reply' in request) return sendInviteReply(row, request.slot, request.photo);
	const response = groupResponse(row, request.respond);
	if (!response) throw new Error(m.dialog_info_push_expired());
	return respondToNotification(row, response, true);
}

/**
 * Accept, decline or answer several notifications on VRChat: one request each, the next only once the last
 * is answered, and none sent again. The server holds what VRChat's Retry-After asks for, so no
 * pace is added here. A row VRChat refuses is noted and the rest go on; anything that would refuse
 * them all ends the run. `isOpen` is asked right before each request, since a row can be answered
 * elsewhere meanwhile, and `onhandled` hears each row that needs nothing more. Aborting, or
 * switching accounts, sends nothing further. A reply is a message to somebody, so one that may
 * have been sent is handled too: sending it again could send it twice.
 */
export async function runBulk(
	request: BulkRequest,
	rows: Notification[],
	{ isOpen, onprogress, onhandled, signal }: { isOpen: (row: Notification) => boolean; onprogress?: (current: number) => void; onhandled?: (row: Notification) => void; signal?: AbortSignal }
): Promise<BulkOutcome> {
	const isReply = typeof request === 'object' && 'reply' in request;
	const account = ownPath();
	const outcome: BulkOutcome = { total: rows.length, done: 0, skipped: 0, failed: [], uncertain: [], unhidden: [], unsent: rows.length };
	for (const row of rows) {
		if (signal?.aborted || ownPath() !== account) break;
		outcome.unsent--;
		onprogress?.(rows.length - outcome.unsent);
		if (isNotificationExpired(row) || !isOpen(row)) {
			outcome.skipped++;
			onhandled?.(row);
			continue;
		}
		try {
			const answer = await bulkSend(request, row);
			if (isReply && (answer as InviteReply)?.hidden === false) outcome.unhidden.push(row);
		} catch (err) {
			const error = ApiError.from(err);
			if (isReply && mayHaveSent(error)) {
				outcome.uncertain.push({ row, message: error.message });
				onhandled?.(row);
				break;
			}
			outcome.failed.push({ row, message: error.message });
			if (refusedAlone(error)) continue;
			break;
		}
		outcome.done++;
		onhandled?.(row);
	}
	return outcome;
}

/** What a finished run says: what was done, then what was not and why. */
export function bulkSummary({ total, done, skipped, failed, uncertain, unhidden, unsent }: BulkOutcome): string {
	const parts = [m.view_notification_bulk_done({ done, total })];
	if (skipped) parts.push(m.view_notification_bulk_skipped({ count: skipped }));
	if (unhidden.length) parts.push(m.view_notification_bulk_unhidden({ count: unhidden.length }));
	if (uncertain.length) parts.push(m.view_notification_bulk_uncertain({ count: uncertain.length, reason: uncertain[0].message }));
	if (failed.length) parts.push(m.view_notification_bulk_failed({ count: failed.length, reason: [...new Set(failed.map((f) => f.message))].slice(0, 3).join('; ') }));
	if (unsent) parts.push(m.view_notification_bulk_unsent({ count: unsent }));
	return parts.join(' ');
}

/** Answer with one of the responses VRChat lists on the notification. */
export const respondToNotification = (n: Notification, response: NotificationResponse, reportFailure = false): Promise<unknown> =>
	api.post(notificationPath(n, '/respond'), { responseType: response.type, responseData: response.data, ...(reportFailure && { reportFailure }) });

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

/** The server's answer to a reply, or nothing when the notification was hidden too. */
type InviteReply = { hidden: boolean } | undefined;

/** Answer an invite or invite request with a saved message, and a picture when one is attached. The server hides it after. */
function sendInviteReply(n: Notification, slot: number, photo: Blob | null): Promise<InviteReply> {
	const path = notificationPath(n, '/invite-response');
	if (!photo) return api.post(path, { responseSlot: slot });
	const form = new FormData();
	form.append('image', photo, 'image.png');
	form.append('responseSlot', String(slot));
	return api.upload(`${path}/photo`, form);
}

export async function replyToInvite(n: Notification, slot: number, photo: Blob | null) {
	const hide = notificationPath(n, '/hide');
	const reply = await sendInviteReply(n, slot, photo);
	if (reply?.hidden === false) offerHideRetry(n, hide);
}
