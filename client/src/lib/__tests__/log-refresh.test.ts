import { beforeEach, expect, test, vi } from 'vitest';
import { api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { forgetPlayerModerations, onModerationChange, playerModerations } from '#lib/people/player-moderations.js';
import { ModerationTable } from '#lib/activity/log-table.svelte.js';
import { FriendLogTable } from '#lib/live/topics/friend-log.svelte.js';
import { SessionPages } from '#lib/activity/session-pages.svelte.js';

vi.mock('#lib/api/client.js', async (original) => ({
	...await original<typeof import('#lib/api/client.js')>(), api: { get: vi.fn(), post: vi.fn(), delete: vi.fn() }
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

test('a forgotten profile read cannot repopulate the moderation cache after a change', async () => {
	const old = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(old.promise).mockResolvedValueOnce([friend]);
	const pending = playerModerations(0);
	forgetPlayerModerations();
	await playerModerations();
	old.resolve([]);
	await pending;
	expect(await playerModerations()).toEqual([friend]);
	expect(get).toHaveBeenCalledTimes(2);
});

test('refresh, clear and unblock reread stored rows, and only refresh posts to VRChat', async () => {
	const log = table();
	const stop = onModerationChange(log.load);
	try {
		get.mockResolvedValueOnce([friend]).mockResolvedValueOnce([]).mockResolvedValueOnce([friend]);
		await log.change('usr_me');
		expect(log.rows).toEqual([friend]);
		await log.change('usr_me', 'mute');
		expect(log.rows).toEqual([]);
		await log.change('usr_me', 'usr_target/block');
		expect(log.rows).toEqual([friend]);
		expect(api.post).toHaveBeenCalledTimes(1);
		expect(api.delete).toHaveBeenCalledWith('/1/accounts/usr_me/moderations/mute');
		expect(api.delete).toHaveBeenCalledWith('/1/accounts/usr_me/moderations/usr_target/block');
		expect(get).toHaveBeenCalledTimes(3);
	} finally {
		stop();
	}
});

test('a stale confirmation, refresh error and late clear cannot change another account', async () => {
	const log = table();
	const stop = onModerationChange(log.load);
	try {
		const clear = Promise.withResolvers<void>();
		const refresh = Promise.withResolvers<void>();
		vi.mocked(api.delete).mockReturnValueOnce(clear.promise);
		vi.mocked(api.post).mockReturnValueOnce(refresh.promise);
		const deleting = log.change('usr_me', 'block');
		const refreshing = log.change('usr_me');
		vrchatAuth.ownerUserId = 'usr_other';
		get.mockResolvedValueOnce([friend]);
		await log.load();
		const calls = vi.mocked(api.delete).mock.calls.length;
		await log.change('usr_me', 'block');
		expect(api.delete).toHaveBeenCalledTimes(calls);
		clear.resolve();
		refresh.reject(new Error('old error'));
		await Promise.all([deleting, refreshing]);
		expect(log.error).toBe('');
		expect(log.rows).toEqual([friend]);
		expect(get).toHaveBeenCalledTimes(1);
	} finally {
		stop();
	}
});

test('another tab invalidates the profile cache and open table without a remote refresh', async () => {
	let message!: (event: { data: string }) => void;
	const post = vi.fn();
	class Channel {
		set onmessage(listener: typeof message) { message = listener; }
		postMessage = post;
	}
	vi.stubGlobal('window', { BroadcastChannel: Channel });
	const log = table();
	const stop = onModerationChange(log.load);
	try {
		get.mockResolvedValueOnce([]).mockResolvedValueOnce([friend]).mockResolvedValueOnce([friend]);
		await playerModerations(0);
		message({ data: 'usr_other' });
		expect(get).toHaveBeenCalledTimes(1);
		message({ data: 'usr_me' });
		expect(await playerModerations()).toEqual([friend]);
		expect(log.rows).toEqual([friend]);
		expect(get).toHaveBeenCalledTimes(3);
		expect(post).not.toHaveBeenCalled();
	} finally {
		stop();
		vi.unstubAllGlobals();
	}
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

test('session topic rows overtake an older page without another read and removals win', async () => {
	const pages = new SessionPages();
	const slow = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(slow.promise);
	const first = pages.reload(view, count);
	const video = { ...stay(3), type: 'VideoPlay', key: 'VideoPlay:4' };
	pages.upsert([video, stay(3), { ...stay(2), timeMs: 1000 }]);
	pages.remove([video.key]);
	slow.resolve(page([2, 1]));
	await first;
	expect(pages.rows.locations.map((r) => r.id)).toEqual([3, 2, 1]);
	expect(pages.rows.locations[1].timeMs).toBe(1000);
	expect(pages.rows.events).toEqual([]);
	pages.upsert([video, { ...video, key: 'Event:9', type: 'Event' }]);
	expect(pages.rows.events).toEqual([video]);
	expect(get).toHaveBeenCalledTimes(1);
});

test('a join before its location is recovered from the shared topic without fetching a page', async () => {
	const pages = new SessionPages();
	get.mockResolvedValueOnce(page([1]));
	await pages.reload(view, count);
	const join = { ...stay(2), type: 'OnPlayerJoined', key: 'OnPlayerJoined:2' };
	pages.upsert([join]);
	expect(pages.rows.events).toEqual([]);
	pages.upsert([stay(2)], [stay(2), join, { ...join, key: 'other', location: 'unrelated' }]);
	expect(pages.rows.events).toEqual([join]);
	expect(get).toHaveBeenCalledTimes(1);
});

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
