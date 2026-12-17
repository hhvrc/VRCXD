import { beforeEach, expect, test, vi } from 'vitest';
import { api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { LogTable } from '#lib/activity/log-table.svelte.js';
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
const table = () => new LogTable<typeof friend>([], 'test', '/friend-log', () => true);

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

test('a hide suppresses old results and coalesces reads until the delete commits', async () => {
	const log = table();
	const reading = Promise.withResolvers<unknown>();
	const deleting = Promise.withResolvers<void>();
	get.mockResolvedValueOnce([friend]).mockReturnValueOnce(reading.promise).mockResolvedValueOnce([]);
	await log.load();
	const stale = log.load();
	const hide = log.hide((row) => row.key === friend.key, () => deleting.promise);
	reading.resolve([friend]);
	await stale;
	await log.load();
	expect(log.rows).toEqual([]);
	expect(get).toHaveBeenCalledTimes(2);
	deleting.resolve();
	await hide;
	expect(get).toHaveBeenCalledTimes(3);
	expect(log.rows).toEqual([]);
});

test('a failed hide restores the row, and an old hide cannot affect a new account', async () => {
	const log = table();
	get.mockResolvedValueOnce([friend]).mockResolvedValueOnce([friend]).mockResolvedValueOnce([]);
	await log.load();
	await log.hide(() => true, async () => { throw new Error('denied'); });
	expect(log.rows).toEqual([friend]);
	expect(log.error).toContain('denied');
	const deleting = Promise.withResolvers<void>();
	const hide = log.hide(() => true, () => deleting.promise);
	vrchatAuth.ownerUserId = 'usr_other';
	await log.load();
	deleting.resolve();
	await hide;
	expect(log.rows).toEqual([]);
	expect(get).toHaveBeenCalledTimes(3);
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
