import type { TopicHandle } from '#lib/api/topics.svelte.js';
import type { Friend, Notification } from '#lib/api/types.js';
import { friendshipChanges } from '#lib/live/topics/friends.js';
import { receivedFromDelta } from '#lib/live/topics/notifications.js';
import { notificationLightsNav } from '#lib/nav/nav-notify.svelte.js';

// The nav dots (the original's notifiedMenus) from the live topics instead of the `notification`
// and `friendship` server events: new notifications light the Notifications entry, friendships
// beginning or ending light the Friend Log entry, until the page is opened.

export type NavDotSources = {
	notifications: TopicHandle<Notification[]>;
	friends: TopicHandle<Friend[]>;
	account: string;
	/** The notification types the Notifications page shows: only those light its dot. */
	filters: () => string[];
	/** Called with the entry's key; the nav drops the dot when that page is the open one. */
	notify: (key: 'notification' | 'friend-log') => void;
};

/**
 * Follows the two topics until the returned function is called. Only deltas light a dot, never a
 * snapshot: the list the client first receives, and the one after a reconnect, are not news.
 *
 * Friend Log: an upsert of a user the list did not hold, or a removal. The users the account's first
 * friend sync found (`initial_user_ids`) light it too, on purpose: the original's dot lit on every
 * `friendship` event, the first sync's included, and what the user sees stays the same.
 */
export function followNavDots({ notifications, friends, account, filters, notify }: NavDotSources): () => void {
	const stops = [
		notifications.onDelta((payload, _before, after) => {
			if (receivedFromDelta(after, payload).some((n) => notificationLightsNav({ version: n.version, type: n.type, senderUserId: n.senderUserId ?? '' }, filters(), account))) notify('notification');
		}),
		friends.onDelta((payload, before) => {
			const { added, removed } = friendshipChanges(before, payload);
			if (added.length || removed.length) notify('friend-log');
		})
	];
	return () => stops.forEach((stop) => stop());
}
