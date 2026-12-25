import { navNotify } from '../nav/nav-notify.svelte.js';
import { describe, expect, test } from 'vitest';
import { create } from '@bufbuild/protobuf';
import { FriendEntrySchema, NotificationEntrySchema, type TopicDelta } from '../gen/vrcx_live_pb.js';
import type { Friend, Notification } from '../api/types.js';
import type { TopicDeltaListener, TopicHandle } from '../api/topics.svelte.js';
import { applyFriendsDelta, friendFromEntry, friendshipChanges } from '../live/topics/friends.js';
import { applyNotificationsDelta, notificationFromEntry, receivedFromDelta } from '../live/topics/notifications.js';
import { followNavDots } from '../nav/nav-dots.js';

const friendEntry = (userId: string, friendNumber: number) => create(FriendEntrySchema, { userId, friendNumber, displayName: userId, state: 'offline' });
const noteEntry = (id: string, type = 'invite', version = 1, senderUserId = 'usr_other') =>
	create(NotificationEntrySchema, { id, type, version, senderUserId, createdAt: { seconds: 1_700_000_000n, nanos: 0 } });

const friendsPayload = (upserts: ReturnType<typeof friendEntry>[], removedUserIds: string[] = [], initialUserIds: string[] = []) =>
	({ case: 'friends', value: { upserts, removedUserIds, initialUserIds } }) as unknown as TopicDelta['payload'];
const notesPayload = (upserts: ReturnType<typeof noteEntry>[], receivedIds: string[], removedIds: string[] = []) =>
	({ case: 'notifications', value: { upserts, removedIds, receivedIds } }) as unknown as TopicDelta['payload'];

const held = (...ids: string[]): Friend[] => ids.map((id, i) => friendFromEntry(friendEntry(id, i + 1)));

describe('what a friends delta says about friendships', () => {
	test('an upsert of a user the list did not hold is a friendship that began; one of a held user is not', () => {
		expect(friendshipChanges(held('usr_a'), friendsPayload([friendEntry('usr_a', 1), friendEntry('usr_b', 2)]))).toEqual({ added: ['usr_b'], removed: [], initial: [] });
	});

	test('a removal is a friendship that ended', () => {
		expect(friendshipChanges(held('usr_a'), friendsPayload([], ['usr_a']))).toEqual({ added: [], removed: ['usr_a'], initial: [] });
	});

	test("the first sync's users are added and named initial", () => {
		const changes = friendshipChanges([], friendsPayload([friendEntry('usr_a', 1), friendEntry('usr_b', 2)], [], ['usr_a', 'usr_b']));
		expect(changes).toEqual({ added: ['usr_a', 'usr_b'], removed: [], initial: ['usr_a', 'usr_b'] });
	});

	test("another topic's payload says nothing", () => {
		expect(friendshipChanges(held('usr_a'), notesPayload([], []))).toEqual({ added: [], removed: [], initial: [] });
	});

	test('the delta still applies as before with the new field present', () => {
		const next = applyFriendsDelta(held('usr_a'), friendsPayload([friendEntry('usr_b', 2)], [], ['usr_b']));
		expect(next?.map((f) => f.userId)).toEqual(['usr_a', 'usr_b']);
	});
});

describe('what a notifications delta says was received', () => {
	test('only the upserts named in received_ids, as the rows after the delta', () => {
		const before: Notification[] = [notificationFromEntry(noteEntry('not_old'))];
		const payload = notesPayload([noteEntry('not_new'), noteEntry('not_old', 'invite', 1)], ['not_new']);
		const after = applyNotificationsDelta(before, payload)!;
		expect(receivedFromDelta(after, payload).map((n) => n.id)).toEqual(['not_new']);
	});

	test('a delta without received_ids, and the topic of another case, received nothing', () => {
		const payload = notesPayload([noteEntry('not_x')], []);
		expect(receivedFromDelta(applyNotificationsDelta([], payload)!, payload)).toEqual([]);
		expect(receivedFromDelta([], friendsPayload([]))).toEqual([]);
	});
});

/** A handle that hands its deltas to whoever listens, as the store would. */
function fake<S>(initial: S) {
	let value = initial;
	const listeners = new Set<TopicDeltaListener<S>>();
	const handle = { get value() { return value; }, status: 'live', listen: () => () => {}, release() {}, onDelta: (l: TopicDeltaListener<S>) => (listeners.add(l), () => listeners.delete(l)) } as unknown as TopicHandle<S>;
	return {
		handle,
		listeners,
		send(payload: TopicDelta['payload'], apply: (value: S) => S | undefined) {
			const before = value;
			value = apply(value)!;
			for (const l of listeners) l(payload, before, value);
		}
	};
}

describe('the nav dots follow the topics', () => {
	function setup(filters: string[] = []) {
		const notifications = fake<Notification[]>([]);
		const friends = fake<Friend[]>(held('usr_a'));
		const lit: string[] = [];
		const stop = followNavDots({ notifications: notifications.handle, friends: friends.handle, account: 'usr_me', filters: () => filters, notify: (key) => lit.push(key) });
		const note = (upserts: ReturnType<typeof noteEntry>[], received: string[]) => {
			const payload = notesPayload(upserts, received);
			notifications.send(payload, (v) => applyNotificationsDelta(v, payload));
		};
		const friend = (payload: TopicDelta['payload']) => friends.send(payload, (v) => applyFriendsDelta(v, payload));
		return { lit, stop, note, friend, notifications, friends };
	}

	test('a received invite lights the Notifications dot; an upsert that was not received does not', () => {
		const { lit, note } = setup();
		note([noteEntry('not_seen')], []);
		expect(lit).toEqual([]);
		note([noteEntry('not_1')], ['not_1']);
		expect(lit).toEqual(['notification']);
	});

	test("a received notification the page's filter or the original's rules would not show does not light it", () => {
		const filtered = setup(['boop']);
		filtered.note([noteEntry('not_1')], ['not_1']);
		expect(filtered.lit).toEqual([]);
		const request = setup();
		request.note([noteEntry('not_2', 'friendRequest')], ['not_2']);
		request.note([noteEntry('not_3', 'invite', 1, 'usr_me')], ['not_3']);
		expect(request.lit).toEqual([]);
		request.note([noteEntry('not_4', 'group.announcement', 2, '')], ['not_4']);
		expect(request.lit).toEqual(['notification']);
	});

	test('a new friend, a removal and the first sync each light the Friend Log dot; a presence change does not', () => {
		const { lit, friend } = setup();
		friend(friendsPayload([friendEntry('usr_a', 1)]));
		expect(lit).toEqual([]);
		friend(friendsPayload([friendEntry('usr_b', 2)]));
		friend(friendsPayload([], ['usr_b']));
		// The first sync's friends are found as new ones and light it, as the original's dot did for every friendship event.
		friend(friendsPayload([friendEntry('usr_c', 3), friendEntry('usr_d', 4)], [], ['usr_c', 'usr_d']));
		expect(lit).toEqual(['friend-log', 'friend-log', 'friend-log']);
	});

	test('nothing lights once stopped', () => {
		const { lit, stop, note, friend, notifications, friends } = setup();
		expect(notifications.listeners.size).toBe(1);
		stop();
		expect(notifications.listeners.size + friends.listeners.size).toBe(0);
		note([noteEntry('not_1')], ['not_1']);
		friend(friendsPayload([friendEntry('usr_z', 9)]));
		expect(lit).toEqual([]);
	});
});

test('the icon stays lit until both notified menus have been visited', () => {
	navNotify.notify('friend-log', '/');
	expect(navNotify.hasActivity).toBe(true);
	navNotify.notify('notification', '/');
	navNotify.remove('friend-log');
	expect(navNotify.hasActivity).toBe(true);
	navNotify.remove('notification');
	expect(navNotify.hasActivity).toBe(false);
});
