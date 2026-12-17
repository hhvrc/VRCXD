import { beforeEach, expect, test, vi } from 'vitest';
import { api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { ModerationTable } from '#lib/activity/log-table.svelte.js';
import { FriendLogTable } from '#lib/live/topics/friend-log.svelte.js';
import { SessionPages } from '#lib/activity/session-pages.svelte.js';

vi.mock('#lib/api/client.js', async (original) => ({
	...await original<typeof import('#lib/api/client.js')>(), api: { get: vi.fn() }
}));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const get = vi.mocked(api.get);
beforeEach(() => {
	get.mockReset();
	vrchatAuth.ownerUserId = 'usr_me';
});

const friend = { type: 'Friend', key: 'Friend:1' };
const table = () => new ModerationTable<typeof friend>([], 'test', () => true);

test('an older log read cannot replace a newer result or finish another account’s load', async () => {
	const log = table();
	const slow = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(slow.promise).mockResolvedValueOnce([friend]);
	const first = log.load();
	await log.load();
	slow.resolve([]);
	await first;
	expect(log.rows).toEqual([friend]);

	const old = Promise.withResolvers<unknown>();
	const current = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(old.promise).mockReturnValueOnce(current.promise);
	const previous = log.load();
	vrchatAuth.ownerUserId = 'usr_other';
	const next = log.load();
	old.resolve([friend]);
	await previous;
	expect(log.rows).toEqual([]);
	expect(log.loading).toBe(true);
	current.resolve([]);
	await next;
	expect(log.loading).toBe(false);
});

const subscription = vi.hoisted(() => ({
	listener: (_rows: unknown[], _status: string) => {},
	value: [] as unknown[],
	status: 'live',
	release: vi.fn()
}));
vi.mock('#lib/api/topics.svelte.js', () => ({
	subscribeTopic: () => ({ ...subscription, get value() { return subscription.value; },
		listen: (listener: typeof subscription.listener) => { subscription.listener = listener; }
	})
}));
const hide = vi.hoisted(() => vi.fn());
vi.mock('#lib/people/friends-api.js', () => ({ hideFriendLogEntry: hide }));

test('a pending hide survives deltas and a failure restores the latest row without a GET', async () => {
	const log = new FriendLogTable([], 'test', () => true);
	const stop = log.follow('usr_me');
	subscription.listener([friend], 'live');
	const pending = Promise.withResolvers<void>();
	hide.mockReturnValueOnce(pending.promise);
	const hiding = log.hide(friend.key);
	const changed = { ...friend, displayName: 'Updated' };
	subscription.value = [changed];
	subscription.listener(subscription.value, 'live');
	expect(log.rows).toEqual([]);
	pending.reject(new Error('refused'));
	await hiding;
	expect(log.rows).toEqual([changed]);
	expect(log.error).toContain('refused');
	expect(get).not.toHaveBeenCalled();
	stop();
});

test('a previous account’s hide cannot touch a new subscription', async () => {
	const log = new FriendLogTable([], 'test', () => true);
	const stop = log.follow('usr_me');
	subscription.listener([friend], 'live');
	const pending = Promise.withResolvers<void>();
	hide.mockReturnValueOnce(pending.promise);
	const hiding = log.hide(friend.key);
	stop();
	const release = log.follow('usr_other');
	subscription.listener([], 'live');
	pending.reject(new Error('refused'));
	await hiding;
	expect(log.rows).toEqual([]);
	expect(log.error).toBe('');
	release();
});

const view = { account: 'usr_me', search: '', from: '', to: '' };
const count = () => 0;
const stay = (id: number) => ({
	key: 'Location:' + id, type: 'Location', id, location: 'room' + id,
	createdAt: '2026-01-01T00:00:00Z', isFriend: false, isFavorite: false
});
const page = (ids: number[], hasMore = false) => ({ locations: ids.map(stay), events: [], hasMore });

test('one trailing refresh runs after a slow older page, even without a later event', async () => {
	const pages = new SessionPages();
	const slow = Promise.withResolvers<unknown>();
	get.mockResolvedValueOnce(page([2], true)).mockReturnValueOnce(slow.promise).mockResolvedValueOnce(page([3, 2], true));
	await pages.reload(view, count);
	const older = pages.more(count);
	await pages.refresh();
	await pages.refresh();
	expect(get).toHaveBeenCalledTimes(2);
	slow.resolve(page([1]));
	await older;
	await vi.waitFor(() => expect(pages.loading).toBe(false));
	expect(get).toHaveBeenCalledTimes(3);
	expect(pages.rows.locations.map((row) => row.id)).toEqual([3, 2, 1]);
	expect(pages.hasMore).toBe(false);
});

test('reconnect crosses a hidden anchor with tied timestamps and keeps the scroll cursor', async () => {
	const pages = new SessionPages();
	const event = { ...stay(20), type: 'VideoPlay', key: 'VideoPlay:20' };
	get.mockResolvedValueOnce(page([4, 3, 2], true))
		.mockResolvedValueOnce({ ...page([15, 14, 13, 12, 11, 10, 9, 8, 7, 6], true), events: [event] })
		.mockResolvedValueOnce({ ...page([5, 3], true), events: [event] })
		.mockResolvedValueOnce(page([1]));
	await pages.reload(view, count);
	await pages.refresh();
	expect(get.mock.calls[2][1]).toEqual({ limit: 10, beforeId: 6 });
	await pages.more(count);
	expect(get.mock.calls[3][1]).toEqual({ limit: 5, beforeId: 2 });
	expect(pages.rows.locations.map((row) => row.id)).toEqual([15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 3, 2, 1]);
	expect(pages.rows.events).toEqual([event]);
});

test('deleting the final stay during a refresh cannot resurrect it or its events', async () => {
	const pages = new SessionPages();
	const slow = Promise.withResolvers<unknown>();
	get.mockResolvedValueOnce(page([1])).mockReturnValueOnce(slow.promise);
	await pages.reload(view, count);
	const reading = pages.refresh();
	pages.remove(['Location:1']);
	expect(pages.rows.locations).toEqual([]);
	slow.resolve({ ...page([1]), events: [{ ...stay(1), type: 'VideoPlay', key: 'VideoPlay:1' }] });
	await reading;
	expect(pages.rows).toEqual({ locations: [], events: [] });
});

test('changing views cancels pending refreshes and preserves filtered results', async () => {
	const pages = new SessionPages();
	const slow = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(slow.promise).mockResolvedValueOnce(page([2])).mockResolvedValueOnce(page([3]));
	const old = pages.reload(view, count);
	await pages.refresh();
	await pages.reload({ ...view, account: 'usr_other', search: 'world' }, count);
	await pages.refresh();
	slow.resolve(page([1]));
	await old;
	expect(pages.rows.locations).toEqual([stay(2)]);
	await pages.reload({ ...view, from: '2026-01-01' }, count);
	await pages.refresh();
	expect(get).toHaveBeenCalledTimes(3);
	expect(pages.rows.locations).toEqual([stay(3)]);
});
