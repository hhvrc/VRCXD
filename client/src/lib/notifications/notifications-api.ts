import { accountPath, api, ApiError, type PagedResult } from '#lib/api/client.js';
import type { Notification } from '#lib/api/types.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { locationText, parseLocation } from '#lib/instances/location.js';
import { sendBoop, sendInvite } from '#lib/people/invites-api.js';
import { worldNames } from '#lib/people/names.svelte.js';
import { toast } from 'svelte-sonner';
import { m } from '#lib/paraglide/messages.js';
import { toastError } from '#lib/helpers/feedback.js';
import { groupResponse, isMessage, personOf, type BulkRequest } from './notification-log.js';
import { boopSender, isNotificationExpired, type NotificationResponse } from './notification-meta.js';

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

/** The notifications a request is under way for, by account: the bell and the Notifications page show the same ones. */
const underWay = new Set<string>();

/** Runs one notification's action, unless one is still under way for it: a second click sends nothing. */
export async function once(n: Notification, work: () => Promise<unknown>): Promise<void> {
	const key = ownPath(`/${n.id}`);
	if (underWay.has(key)) return;
	underWay.add(key);
	try {
		await work();
	} finally {
		underWay.delete(key);
	}
}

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
	/** Messages nobody confirmed or refused, which may have reached the other person. */
	uncertain: { row: Notification; message: string }[];
	/** Messages that were sent, but whose notification could not be hidden. They count as done. */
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

/** A failed message as it is shown: when it may have arrived it says so, since trying again could send it twice. */
function messageError(err: unknown): Error {
	const error = ApiError.from(err);
	return mayHaveSent(error) ? new Error(m.view_notification_maybe_sent({ reason: error.message })) : error;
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

/** The one request a row of a bulk run gets. A message answers whether its notification was hidden. `sent` says the person already got theirs. */
async function bulkSend(request: BulkRequest, row: Notification, worldName: string, sent: boolean): Promise<unknown> {
	if (request === 'accept') return acceptNotification(row);
	if (request === 'decline') return hideNotification(row);
	if ('reply' in request) return sendInviteReply(row, request.slot, request.photo);
	if ('invite' in request) {
		const hide = notificationPath(row, '/hide');
		if (!sent) await sendInvite(row.senderUserId!, request.invite, worldName);
		try {
			await api.post(hide, {});
		} catch {
			return { hidden: false };
		}
		return undefined;
	}
	// The server hides every boop of that person along with the first.
	if ('boop' in request) return sent ? undefined : sendBoop(boopSender(row)!, request.boop);
	const response = groupResponse(row, request.respond);
	if (!response) throw new Error(m.dialog_info_push_expired());
	return respondToNotification(row, response);
}

/**
 * Accept, decline or answer several notifications on VRChat: one request each, the next only once the last
 * is answered, and none sent again. The server holds what VRChat's Retry-After asks for, so no
 * pace is added here. A row VRChat refuses is noted and the rest go on; anything that would refuse
 * them all ends the run. `isOpen` is asked right before each request, since a row can be answered
 * elsewhere meanwhile, and `onhandled` hears each row that needs nothing more. Aborting, or
 * switching accounts, sends nothing further, and so does `proceed` once it says no. A reply, an
 * invite and a boop are messages to somebody, so one that may have been sent is handled too:
 * sending it again could send it twice. An invite or boop goes to each person once.
 */
export async function runBulk(
	request: BulkRequest,
	rows: Notification[],
	{ isOpen, proceed, onprogress, onhandled, signal }: { isOpen: (row: Notification) => boolean; proceed?: () => boolean; onprogress?: (current: number) => void; onhandled?: (row: Notification) => void; signal?: AbortSignal }
): Promise<BulkOutcome> {
	const message = isMessage(request);
	const isBoop = typeof request === 'object' && 'boop' in request;
	const again = isBoop && !!request.again;
	const account = ownPath();
	const outcome: BulkOutcome = { total: rows.length, done: 0, skipped: 0, failed: [], uncertain: [], unhidden: [], unsent: rows.length };
	// Read before the first check, so that nothing is waited for between checking the account and sending.
	const worldName = typeof request === 'object' && 'invite' in request ? await worldNameOf(request.invite) : '';
	/** What became of each person's invite or boop: true once sent, or why it was refused. */
	const people = new Map<string, true | string>();
	for (const row of rows) {
		if (signal?.aborted || ownPath() !== account || proceed?.() === false) break;
		outcome.unsent--;
		onprogress?.(rows.length - outcome.unsent);
		const person = personOf(request, row);
		const earlier = person ? people.get(person) : undefined;
		if (typeof earlier === 'string') {
			outcome.failed.push({ row, message: earlier });
			continue;
		}
		// The boop that answered this person closed their other rows as well.
		const answered = isBoop && earlier;
		if (underWay.has(ownPath(`/${row.id}`))) {
			// The bell is answering it right now. How that goes is not known, so it stays selected.
			outcome.skipped++;
			continue;
		}
		if (!answered && ((!again && isNotificationExpired(row)) || !isOpen(row))) {
			outcome.skipped++;
			onhandled?.(row);
			continue;
		}
		try {
			let answer: unknown;
			await once(row, async () => (answer = await bulkSend(request, row, worldName, !!earlier)));
			if (person) people.set(person, true);
			if (message && (answer as InviteReply)?.hidden === false) outcome.unhidden.push(row);
		} catch (err) {
			const error = ApiError.from(err);
			if (message && mayHaveSent(error)) {
				outcome.uncertain.push({ row, message: error.message });
				onhandled?.(row);
				break;
			}
			outcome.failed.push({ row, message: error.message });
			if (person) people.set(person, error.message);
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

/**
 * Answer with one of the responses VRChat lists on the notification. The original hides the
 * notification when VRChat refuses the answer; here the refusal is reported and the notification
 * stays, so nobody takes a join request for accepted that was not.
 */
export const respondToNotification = (n: Notification, response: NotificationResponse): Promise<unknown> =>
	api.post(notificationPath(n, '/respond'), { responseType: response.type, responseData: response.data, reportFailure: true });

/** Ask the server to read the account's notifications from VRChat again. */
export const refreshNotifications = (): Promise<unknown> => api.post(ownPath('/notifications/refresh'), {});

/** The world's name for an invite, which VRChat shows in it; empty when it is unknown, as inviteToLocation sends it. */
const worldNameOf = async (location: string) => (await worldNames.load(parseLocation(location).worldId)) ?? '';

/** Where an invite goes, as its confirmation names it. */
export function invitePlace(location: string): string {
	const parsed = parseLocation(location);
	return locationText(parsed, undefined, worldNames.get(parsed.worldId));
}

/**
 * The original's Invite on an invite request: invite the sender to where you are, then hide the
 * request. Nothing is sent without a location or a sender, nor when the account was switched, or
 * `stillThere` says you left, while the world's name was looked up.
 */
export async function inviteAndHide(n: Notification, location: string | null | undefined, stillThere: () => boolean = () => true): Promise<void> {
	if (!location || !n.senderUserId) return;
	const hide = notificationPath(n, '/hide');
	const worldName = await worldNameOf(location);
	if (notificationPath(n, '/hide') !== hide) return;
	if (!stillThere()) throw new Error(m.view_notification_invite_moved());
	try {
		await sendInvite(n.senderUserId, location, worldName);
	} catch (err) {
		throw messageError(err);
	}
	try {
		await api.post(hide, {});
	} catch {
		offerHideRetry(n, hide);
	}
}

/**
 * Boop the sender of a boop back. The server hides their boops before it sends, so after a refusal
 * the row can no longer be answered: the toast offers to send again. One that may have arrived is
 * reported without that offer.
 */
export async function boopBack(n: Notification, emoji: string): Promise<void> {
	const sender = boopSender(n);
	if (!sender) throw new Error(m.view_notification_boop_no_sender());
	const account = ownPath();
	try {
		await sendBoop(sender, emoji);
	} catch (err) {
		if (ownPath() !== account) return;
		const error = ApiError.from(err);
		if (mayHaveSent(error)) throw messageError(error);
		toast.error(error.message, {
			action: {
				label: m.view_notification_boop_retry(),
				onClick: () => {
					if (ownPath() === account) void once(n, () => boopBack(n, emoji)).catch(toastError);
				}
			}
		});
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
	let reply: InviteReply;
	try {
		reply = await sendInviteReply(n, slot, photo);
	} catch (err) {
		throw messageError(err);
	}
	if (reply?.hidden === false) offerHideRetry(n, hide);
}
