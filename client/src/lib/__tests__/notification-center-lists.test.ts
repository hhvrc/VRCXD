import { describe, expect, test, vi } from 'vitest';
import type { Notification } from '../api/types.js';

const post = vi.hoisted(() => vi.fn(async () => ({})));
const get = vi.hoisted(() => vi.fn(async () => ({ items: [] })));
vi.mock('#lib/api/client.js', async () => ({ api: { get, post }, accountPath: (await import('./helpers/mocks.js')).accountPath }));
const toastError = vi.hoisted(() => vi.fn());
vi.mock('#lib/helpers/feedback.js', () => ({ toastError }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/live/topics/notifications.svelte.js', () => import('./helpers/mocks.js').then((m) => ({ notificationsTopic: m.quietTopic })));

const { notificationCenter } = await import('../notifications/notification-center.svelte.js');

const HOUR = 60 * 60 * 1000;
const now = Date.parse('2026-03-23T12:00:00Z');
const row = (id: string, type: string, seen: boolean, hoursAgo: number) =>
	({ id, type, seen, createdAt: new Date(now - hoursAgo * HOUR).toISOString() }) as Notification;

// The original's NotificationList and NotificationCenterSheet lists behind the sidebar bell.
describe('notification center lists', () => {
	test('unseen ones come newest first, then the seen ones of the last day', () => {
		notificationCenter.rows = [row('old', 'friendRequest', false, 5), row('new', 'invite', false, 1), row('recent1', 'boop', true, 2), row('stale', 'invite', true, 30)];
		notificationCenter.now = now;
		expect(notificationCenter.unseenIn('friend').map((n) => n.id)).toEqual(['new', 'old']);
		expect(notificationCenter.recentIn('friend').map((n) => n.id)).toEqual(['recent1']);
	});

	test('nothing new gives empty lists', () => {
		notificationCenter.rows = [];
		expect(notificationCenter.unseenIn('friend')).toEqual([]);
		expect(notificationCenter.recentIn('friend')).toEqual([]);
		expect(notificationCenter.hasUnseen).toBe(false);
	});

	test('group notifications sit under the group tab only', () => {
		notificationCenter.rows = [row('g', 'group.announcement', false, 1)];
		notificationCenter.now = now;
		expect(notificationCenter.unseenIn('group').map((n) => n.id)).toEqual(['g']);
		expect(notificationCenter.unseenIn('friend')).toEqual([]);
		expect(notificationCenter.unseenIn('other')).toEqual([]);
	});

	test('Mark all as read asks the server and reads nothing: the seen rows come back over the topic', async () => {
		await notificationCenter.markAllSeen();
		expect(post).toHaveBeenCalledWith('/1/accounts/usr_me/notifications/see-all', {});
		expect(get).not.toHaveBeenCalled();
		expect(toastError).not.toHaveBeenCalled();
	});

	test('Mark all as read that the server refuses says so', async () => {
		const refused = new Error('VRChat is unreachable');
		post.mockRejectedValueOnce(refused);
		await notificationCenter.markAllSeen();
		expect(toastError).toHaveBeenCalledWith(refused);
	});
});

const { vrchatAuth } = await import('../api/vrchat-auth.svelte.js');

test('leaving a tab skips expired rows and waits for confirmed seen changes even after a mixed batch', async () => {
	vi.useFakeTimers();
	try {
		vi.setSystemTime(now);
		notificationCenter.start();
		post.mockClear();
		const rows = [row('failed', 'invite', false, 1), row('ok', 'invite', false, 1), { ...row('expired', 'invite', false, 1), expiresAt: new Date(now + 1).toISOString() }];
		notificationCenter.rows = rows;
		notificationCenter.shown(rows);
		vi.setSystemTime(now + 1);
		post.mockRejectedValueOnce(new Error('refused'));
		await notificationCenter.flushSeen();
		expect(post.mock.calls).toEqual([['/1/accounts/usr_me/notifications/failed/see', {}], ['/1/accounts/usr_me/notifications/ok/see', {}]]);
		expect(notificationCenter.unseen).toEqual(rows);
		notificationCenter.rows = [row('recent', 'invite', true, 23)];
		notificationCenter.now = now + HOUR;
		expect(notificationCenter.recentIn('friend')).toEqual([]);
	} finally {
		vi.useRealTimers();
	}
});

test('switching accounts drops pending rows and prevents an old flush from touching the new account', async () => {
	notificationCenter.start();
	post.mockClear();
	const pending = Promise.withResolvers<object>();
	post.mockImplementationOnce(() => pending.promise);
	notificationCenter.rows = [row('one', 'invite', false, 1), row('two', 'invite', false, 1)];
	notificationCenter.shown(notificationCenter.rows);
	const flush = notificationCenter.flushSeen();
	await Promise.resolve();
	notificationCenter.shown(notificationCenter.rows);
	vrchatAuth.ownerUserId = 'usr_next';
	notificationCenter.start();
	notificationCenter.rows = [row('one', 'invite', false, 1)];
	pending.resolve({});
	await flush;
	await notificationCenter.flushSeen();
	expect(post.mock.calls).toEqual([['/1/accounts/usr_me/notifications/one/see', {}]]);
	expect(notificationCenter.rows[0].seen).toBe(false);
	vrchatAuth.ownerUserId = 'usr_me';
	notificationCenter.start();
});

test('signing out clears the bell even if the same account signs back in', async () => {
	notificationCenter.start();
	post.mockClear();
	notificationCenter.open = true;
	notificationCenter.rows = notificationCenter.allRows = [row('old', 'invite', false, 1)];
	notificationCenter.shown(notificationCenter.rows);
	vrchatAuth.ownerUserId = '';
	notificationCenter.start();
	expect(notificationCenter.open).toBe(false);
	expect(notificationCenter.rows).toEqual([]);
	expect(notificationCenter.allRows).toEqual([]);
	vrchatAuth.ownerUserId = 'usr_me';
	notificationCenter.start();
	notificationCenter.rows = [row('old', 'invite', false, 1)];
	await notificationCenter.flushSeen();
	expect(post).not.toHaveBeenCalled();
});
