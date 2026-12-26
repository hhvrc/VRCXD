import type { Notification } from '#lib/api/types.js';
import { boopSender, canDecline, isNotificationExpired, notificationLabel, type NotificationResponse } from './notification-meta.js';

// The Notifications page's rows from its two sources: the table as read over REST when the page
// opened, and the notifications topic's rows, which the server keeps current.

const ts = (n: Notification) => Date.parse(n.createdAt) || 0;

/**
 * The table with the topic's rows laid over what REST returned, newest first, at most `max`.
 *
 * The topic carries the account's newest notifications and everything since, so for the time it
 * covers it is the truth: its row replaces REST's, and a REST row from that time that the topic
 * does not have was taken off the page or answered since it was read, and is dropped. What is at
 * or before the topic's oldest row is older than the topic carries, and stays as REST read it.
 */
export function mergeNotificationLog(live: Notification[], rest: Notification[], max: number): Notification[] {
	if (live.length === 0) return rest.slice(0, max);
	const ids = new Set(live.map((n) => n.id));
	const floor = Math.min(...live.map(ts));
	// At the floor itself a row may be one the topic's cap cut off beside its oldest, so it is kept.
	const older = rest.filter((n) => !ids.has(n.id) && ts(n) <= floor);
	return [...live, ...older].sort((a, b) => ts(b) - ts(a)).slice(0, max);
}

/**
 * Whether a row can be deleted from the log. Friend requests cannot, as in the original's table:
 * they are accepted or declined instead.
 */
export const canDeleteLog = (row: Notification): boolean => row.type !== 'friendRequest' && row.type !== 'ignoredFriendRequest';

/**
 * The rows a bulk delete takes: the picked ones that are still listed. A row the filters hide or
 * that left the table since it was picked is never deleted unseen.
 */
export function selectedLogRows(listed: Notification[], selected: ReadonlySet<string>): Notification[] {
	return listed.filter((row) => selected.has(row.id) && canDeleteLog(row));
}

/** The bulk actions that need nothing but the row. */
export type BulkAction = 'accept' | 'decline';

/** Whether a bulk action takes a row: the rows that show the same button of their own, so still open and from somebody else. */
export function canBulk(action: BulkAction, row: Notification, account: string | null | undefined, now = Date.now()): boolean {
	if (!account || row.senderUserId === account || isNotificationExpired(row, now)) return false;
	return action === 'accept' ? row.type === 'friendRequest' : canDecline(row);
}

/** The two kinds a saved message answers. Each has its own set of messages, so they are never answered in one run. */
export type ReplyKind = 'invite' | 'requestInvite';

/** Everything a bulk run can send: an action, one saved message to every row, or the same button of every group row. */
export type BulkRequest =
	| BulkAction
	| { reply: ReplyKind; slot: number; photo: Blob | null }
	| { respond: string }
	/** An invite to this location in answer to invite requests. */
	| { invite: string }
	/** This emoji, or none when empty, to whoever sent a boop. `again` sends one VRChat refused: the server hides the boop before it answers it, so its row is closed by then. */
	| { boop: string; again?: boolean };

/** Whether a request sends somebody something that a second try would send twice. */
export const isMessage = (request: BulkRequest): boolean => typeof request === 'object' && !('respond' in request);

/** Who an invite or boop goes to. One run sends each of them a single one, however many of their rows are picked. */
export function personOf(request: BulkRequest, row: Notification): string | undefined {
	if (typeof request === 'string') return undefined;
	if ('invite' in request) return row.senderUserId || undefined;
	return 'boop' in request ? boopSender(row) : undefined;
}

/**
 * The group notices whose responses can be sent in bulk. Taking over a group (group.transfer) is
 * left to its own row, and so is what is not a group's.
 */
const GROUP_RESPONSE_TYPES: ReadonlySet<string> = new Set(['group.invite', 'group.joinRequest', 'group.announcement', 'group.informative', 'group.event.created', 'group.event.starting', 'event.announcement']);

/** What makes two rows' buttons the same one: the notice's type, and all of the response the user sees. Its data is the row's own. */
const responseKey = (row: Notification, response: NotificationResponse) => JSON.stringify([row.type, response.type, response.text, response.icon ?? '']);

/**
 * The response a group row offers under this key, with that row's own data. A link only opens
 * something and a reply needs a text, so neither is one; nor is a response the row lists twice,
 * since the two cannot be told apart.
 */
export function groupResponse(row: Notification, key: string): NotificationResponse | undefined {
	if (!GROUP_RESPONSE_TYPES.has(row.type)) return undefined;
	const offered = (row.responses ?? []).filter((r) => r.type !== 'link' && r.icon !== 'reply' && responseKey(row, r) === key);
	return offered.length === 1 ? offered[0] : undefined;
}

/** Whether a bulk request takes a row: it is open, from somebody else, and shows that same button of its own. */
export function canSend(request: BulkRequest, row: Notification, account: string | null | undefined, now = Date.now()): boolean {
	if (typeof request === 'string') return canBulk(request, row, account, now);
	if (!account || row.senderUserId === account) return false;
	if (isNotificationExpired(row, now) && !('boop' in request && request.again)) return false;
	if ('reply' in request) return row.type === request.reply;
	if ('invite' in request) return row.type === 'requestInvite' && !!request.invite && !!personOf(request, row);
	if ('boop' in request) return row.type === 'boop' && !!personOf(request, row);
	return !!groupResponse(row, request.respond);
}

/**
 * Whether a confirmed row may still be sent, from the row as it is listed now. A group response
 * whose data changed since is not the one that was confirmed.
 */
export function stillOpen(request: BulkRequest, confirmed: Notification, current: Notification | undefined, account: string | null | undefined): boolean {
	if (!current || !canSend(request, current, account)) return false;
	if (typeof request === 'string' || !('respond' in request)) return true;
	return groupResponse(current, request.respond)?.data === groupResponse(confirmed, request.respond)?.data;
}

export type GroupChoice = { key: string; type: string; text: string; destructive: boolean; rows: Notification[] };

/** The group responses the picked rows offer, each with the rows that offer it, in the order they are listed. */
export function groupChoices(rows: Notification[], account: string | null | undefined, now = Date.now()): GroupChoice[] {
	const choices = new Map<string, GroupChoice>();
	for (const row of rows) {
		for (const response of row.responses ?? []) {
			const key = responseKey(row, response);
			if (!canSend({ respond: key }, row, account, now)) continue;
			const choice = choices.get(key) ?? { key, type: row.type, text: response.text, destructive: response.icon === 'ban' || response.icon === 'cancel', rows: [] };
			choice.rows.push(row);
			choices.set(key, choice);
		}
	}
	return [...choices.values()];
}

/** Whether a row gets a checkbox: at least one bulk action takes it. */
export const canSelectRow = (row: Notification, account: string | null | undefined, now = Date.now()): boolean =>
	canDeleteLog(row) || canBulk('accept', row, account, now) || canBulk('decline', row, account, now);

/** One line per label with how often it comes, in the order they are listed, and after `max` lines how many labels are left. */
export function countLabels(labels: string[], max = Infinity): string {
	const counts = new Map<string, number>();
	for (const label of labels) counts.set(label, (counts.get(label) ?? 0) + 1);
	const lines = [...counts].map(([label, count]) => `${label}: ${count}`);
	return (lines.length > max ? [...lines.slice(0, max), `+${lines.length - max}`] : lines).join('\n');
}

/** What a confirmation lists before anything is sent: how many rows of each type. */
export const countByType = (rows: Notification[]): string => countLabels(rows.map((row) => notificationLabel(row.type)));

/** Like the original's table, search within the selected types. Also match the title and raw type. */
export function filterNotificationLog(rows: Notification[], types: readonly string[], search: string): Notification[] {
	const term = search.trim().toLowerCase();
	return rows.filter(
		(row) =>
			(types.length === 0 || types.includes(row.type)) &&
			(!term || [row.senderDisplayName, row.title, row.message, row.type].some((value) => (value ?? '').toLowerCase().includes(term)))
	);
}
