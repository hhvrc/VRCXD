import { beforeEach, describe, expect, test, vi } from 'vitest';
import { create, type MessageInitShape } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import { NotificationEntrySchema } from '../gen/vrcx_live_pb.js';
import type { Notification } from '../api/types.js';
import { applyNotificationsDelta, applyNotificationsSnapshot, notificationFromEntry } from '../live/topics/notifications.js';
import { filterNotificationLog, mergeNotificationLog } from '../notifications/notification-log.js';

const get = vi.hoisted(() => vi.fn());
const post = vi.hoisted(() => vi.fn(async () => ({})));
vi.mock('#lib/api/client.js', async () => ({ api: { get, post }, accountPath: (await import('./helpers/mocks.js')).accountPath }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => ({ vrchatAuth: { ownerUserId: 'usr_me' } }));

type Listener = (value: Notification[] | undefined, status: string) => void;
const topic = vi.hoisted(() => ({
	mode: 'connecting',
	listeners: [] as Listener[],
	emit(value: Notification[] | undefined, status: string) {
		for (const listener of this.listeners) listener(value, status);
	}
}));
vi.mock('#lib/live/topics/notifications.svelte.js', () => ({
	notificationsTopic: () => ({
		value: undefined,
		status: topic.mode,
		listen(listener: Listener) {
			topic.listeners.push(listener);
			listener(undefined, topic.mode);
			return () => {};
		},
		release() {}
	})
}));

const at = (minute: number) => timestampFromDate(new Date(Date.UTC(2026, 10, 18, 12, minute)));
const entry = (id: string, minute: number, more: MessageInitShape<typeof NotificationEntrySchema> = {}) =>
	create(NotificationEntrySchema, { id, version: 1, type: 'invite', message: '', createdAt: at(minute), ...more });
const snapshot = (...entries: ReturnType<typeof entry>[]) => applyNotificationsSnapshot({ case: 'notifications', value: { notifications: entries } } as never)!;
const delta = (rows: Notification[], upserts: ReturnType<typeof entry>[], removedIds: string[] = []) =>
	applyNotificationsDelta(rows, { case: 'notifications', value: { upserts, removedIds } } as never);

// The topic's payloads as the rows GET notifications returns.
describe('notifications topic codec', () => {
	test('an entry becomes the REST row: empty strings and unset times are left out, JSON text is parsed', () => {
		const row = notificationFromEntry(
			entry('not_1', 5, {
				version: 2,
				type: 'group.announcement',
				senderUserId: 'usr_bob',
				senderDisplayName: 'Bob',
				title: 'News',
				message: 'hello',
				detailsJson: '{"groupName":"Club"}',
				responsesJson: '[{"type":"delete","data":"","text":"Dismiss"}]',
				seen: true,
				expiresAt: at(30)
			})
		);
		expect(row).toEqual({
			id: 'not_1',
			version: 2,
			type: 'group.announcement',
			senderUserId: 'usr_bob',
			senderDisplayName: 'Bob',
			title: 'News',
			message: 'hello',
			imageUrl: undefined,
			link: undefined,
			linkText: undefined,
			details: { groupName: 'Club' },
			responses: [{ type: 'delete', data: '', text: 'Dismiss' }],
			seen: true,
			hidden: false,
			createdAt: '2026-11-18T12:05:00.000Z',
			expiresAt: '2026-11-18T12:30:00.000Z'
		});
		const bare = notificationFromEntry(entry('not_2', 6, { detailsJson: 'not json' }));
		expect([bare.details, bare.responses, bare.expiresAt, bare.senderUserId]).toEqual([undefined, undefined, undefined, undefined]);
	});

	test('a snapshot is the list as sent, and another topic\'s payload is not ours', () => {
		expect(snapshot(entry('b', 2), entry('a', 1)).map((n) => n.id)).toEqual(['b', 'a']);
		expect(applyNotificationsSnapshot({ case: 'friends', value: { friends: [] } } as never)).toBeUndefined();
		expect(applyNotificationsDelta([], { case: 'friends', value: { upserts: [], removedUserIds: [] } } as never)).toBeUndefined();
	});

	test('a delta replaces, adds and removes rows and keeps the list newest first', () => {
		const rows = snapshot(entry('b', 2), entry('a', 1));
		const next = delta(rows, [entry('c', 3), entry('a', 1, { seen: true })], ['b'])!;
		expect(next.map((n) => [n.id, n.seen])).toEqual([['c', false], ['a', true]]);
		expect(next).not.toBe(rows);
		// Two at the same instant are ordered by id, as the server orders them.
		expect(delta(rows, [entry('a2', 1)])!.map((n) => n.id)).toEqual(['b', 'a', 'a2']);
	});

	test('an empty delta leaves the same array', () => {
		const rows = snapshot(entry('a', 1));
		expect(delta(rows, [])).toBe(rows);
	});
});

// The bell follows the topic and has no other way to read its rows.
describe('notification center and the topic', () => {
	const row = (id: string, more: Partial<Notification> = {}): Notification => ({ id, version: 1, type: 'invite', message: '', seen: false, hidden: false, createdAt: '2026-11-18T12:00:00.000Z', ...more });

	beforeEach(() => {
		vi.useFakeTimers();
		vi.resetModules();
		topic.listeners = [];
		topic.mode = 'connecting';
		get.mockReset();
		post.mockClear();
	});

	async function started() {
		const { notificationCenter } = await import('../notifications/notification-center.svelte.js');
		notificationCenter.start();
		return notificationCenter;
	}

	test('the snapshot and deltas are the rows, without the hidden ones, and nothing is read over REST', async () => {
		const center = await started();
		expect(center.rows).toEqual([]);
		topic.emit([row('a'), row('gone', { hidden: true })], 'live');
		expect(center.rows.map((n) => n.id)).toEqual(['a']);
		// The Notifications page lists the hidden ones too.
		expect(center.allRows.map((n) => n.id)).toEqual(['a', 'gone']);

		topic.emit([row('b'), row('a', { seen: true })], 'live');
		expect(center.rows.map((n) => [n.id, n.seen])).toEqual([['b', false], ['a', true]]);
		await vi.advanceTimersByTimeAsync(60_000);
		expect(get).not.toHaveBeenCalled();
	});

	test('marking all seen asks the server and reads nothing: the seen rows come back as a delta', async () => {
		const center = await started();
		topic.emit([row('a')], 'live');
		await center.markAllSeen();
		expect(post).toHaveBeenCalledTimes(1);
		expect(get).not.toHaveBeenCalled();
		expect(center.rows.map((n) => n.seen)).toEqual([false]);
		topic.emit([row('a', { seen: true })], 'live');
		expect(center.hasUnseen).toBe(false);
	});

	test('while the socket has not delivered, and when the server refuses, the bell is empty and reads nothing', async () => {
		const center = await started();
		await vi.advanceTimersByTimeAsync(60_000);
		topic.emit(undefined, 'closed');
		expect(center.rows).toEqual([]);
		expect(get).not.toHaveBeenCalled();
	});
});

// The Notifications page: the table REST returned when it opened, with the topic's rows over it.
describe('notification log merge', () => {
	const at = (minute: number) => new Date(Date.UTC(2026, 10, 18, 12, minute)).toISOString();
	const row = (id: string, minute: number, more: Partial<Notification> = {}): Notification => ({ id, version: 1, type: 'invite', message: '', seen: false, hidden: false, createdAt: at(minute), ...more });

	test('without topic rows the table is what REST returned, cut to the table size', () => {
		expect(mergeNotificationLog([], [row('b', 2), row('a', 1)], 1).map((n) => n.id)).toEqual(['b']);
	});

	test("the topic's row replaces REST's, and new ones come first", () => {
		const rest = [row('b', 2), row('a', 1)];
		const live = [row('c', 3), row('b', 2, { seen: true }), row('a', 1)];
		expect(mergeNotificationLog(live, rest, 10).map((n) => [n.id, n.seen])).toEqual([['c', false], ['b', true], ['a', false]]);
	});

	test('rows older than the topic carries stay as REST read them', () => {
		const rest = [row('c', 30), row('b', 20), row('old2', 10), row('old1', 5)];
		const live = [row('c', 30), row('b', 20)];
		expect(mergeNotificationLog(live, rest, 10).map((n) => n.id)).toEqual(['c', 'b', 'old2', 'old1']);
		expect(mergeNotificationLog(live, rest, 3).map((n) => n.id)).toEqual(['c', 'b', 'old2']);
	});

	test('a row from the time the topic covers that it no longer has was removed, and goes', () => {
		const rest = [row('c', 30), row('removed', 25), row('b', 20), row('old', 5)];
		const live = [row('c', 30), row('b', 20)];
		expect(mergeNotificationLog(live, rest, 10).map((n) => n.id)).toEqual(['c', 'b', 'old']);
	});

	test("a row at the very time of the topic's oldest is kept: the cap may have cut it off", () => {
		const rest = [row('b', 20), row('tie', 20), row('old', 5)];
		expect(mergeNotificationLog([row('b', 20)], rest, 10).map((n) => n.id).sort()).toEqual(['b', 'old', 'tie']);
	});
});

test('notification search stays within the selected types until the picker is cleared', () => {
	const rows = snapshot(
		entry('title', 4, { type: 'group.queueReady', title: 'Club News' }),
		entry('message', 3, { type: 'invite', message: 'Club Invite' }),
		entry('sender', 2, { type: 'boop', senderDisplayName: 'Club Member' }),
		entry('response', 1, { type: 'inviteResponse', message: 'Club Reply' })
	);
	const ids = (types: string[], text: string) => filterNotificationLog(rows, types, text).map((n) => n.id);
	expect(ids(['group.queueReady'], '  cLuB ')).toEqual(['title']);
	expect(ids(['invite'], 'club')).toEqual(['message']);
	expect(ids([], 'club')).toEqual(['title', 'message', 'sender', 'response']);
	expect(ids([], 'queueready')).toEqual(['title']);
	expect(ids(['invite', 'boop'], '   ')).toEqual(['message', 'sender']);
});
