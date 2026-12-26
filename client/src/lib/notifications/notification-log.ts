import type { Notification } from '#lib/api/types.js';
import { canDecline, isNotificationExpired, notificationLabel } from './notification-meta.js';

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

/** The bulk actions that reach VRChat. Invites, replies and group responses each need an answer of their own, so they stay one at a time. */
export type BulkAction = 'accept' | 'decline';

/** Whether a bulk action takes a row: the rows that show the same button of their own, so still open and from somebody else. */
export function canBulk(action: BulkAction, row: Notification, account: string | null | undefined, now = Date.now()): boolean {
	if (!account || row.senderUserId === account || isNotificationExpired(row, now)) return false;
	return action === 'accept' ? row.type === 'friendRequest' : canDecline(row);
}

/** Whether a row gets a checkbox: at least one bulk action takes it. */
export const canSelectRow = (row: Notification, account: string | null | undefined, now = Date.now()): boolean =>
	canDeleteLog(row) || canBulk('accept', row, account, now) || canBulk('decline', row, account, now);

/** What a confirmation lists before anything is sent: how many rows of each type, in the order they are listed. */
export function countByType(rows: Notification[]): string {
	const counts = new Map<string, number>();
	for (const row of rows) counts.set(row.type, (counts.get(row.type) ?? 0) + 1);
	return [...counts].map(([type, count]) => `${notificationLabel(type)}: ${count}`).join('\n');
}

/** Like the original's table, search within the selected types. Also match the title and raw type. */
export function filterNotificationLog(rows: Notification[], types: readonly string[], search: string): Notification[] {
	const term = search.trim().toLowerCase();
	return rows.filter(
		(row) =>
			(types.length === 0 || types.includes(row.type)) &&
			(!term || [row.senderDisplayName, row.title, row.message, row.type].some((value) => (value ?? '').toLowerCase().includes(term)))
	);
}
