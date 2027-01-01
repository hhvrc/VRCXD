import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
vi.mock('#lib/api/client.js', () => ({ api: { get: (...args: unknown[]) => get(...args) } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const { worldNames, groupNames } = await import('../people/names.svelte.js');

// The notifications' world names (a friend's GPS, Online), through the shared cache as the
// original's getWorldName reads its world refs: a friend hopping instances of one world asks once.
describe('world names for notifications', () => {
	beforeEach(() => {
		get.mockReset();
	});

	test('a name is asked for once, however many events want it at the same time', async () => {
		get.mockResolvedValue([{ id: 'wrld_club', name: 'Club' }]);
		const names = await Promise.all([worldNames.load('wrld_club'), worldNames.load('wrld_club'), worldNames.load('wrld_club')]);
		expect(names).toEqual(['Club', 'Club', 'Club']);
		expect(await worldNames.load('wrld_club')).toBe('Club');
		expect(get).toHaveBeenCalledTimes(1);
	});

	test('the sync read and the awaited one share the cache', async () => {
		get.mockResolvedValue([{ id: 'wrld_lobby', name: 'Lobby' }]);
		expect(worldNames.get('wrld_lobby')).toBeUndefined();
		expect(await worldNames.load('wrld_lobby')).toBe('Lobby');
		expect(worldNames.get('wrld_lobby')).toBe('Lobby');
		expect(get).toHaveBeenCalledTimes(1);
	});

	test('one mixed page shares a label request and keeps thumbnails and icons', async () => {
		get.mockResolvedValue([
			{ id: 'grp_one', name: 'Group', imageUrl: 'icon' },
			{ id: 'wrld_one', name: 'World', imageUrl: 'thumb' }
		]);
		expect(await Promise.all([worldNames.load('wrld_one'), groupNames.load('grp_one')])).toEqual(['World', 'Group']);
		expect(get).toHaveBeenCalledExactlyOnceWith('/1/locations/labels', { ids: 'wrld_one,grp_one' });
		expect(worldNames.image('wrld_one')).toBe('thumb');
		expect(groupNames.image('grp_one')).toBe('icon');
	});

	// Each used to be a GET /1/worlds/{id} or /1/groups/{id} of its own, which queued behind the
	// browser's six connections.
	test('a page of names the server has never seen is fetched in one more request', async () => {
		const ids = Array.from({ length: 20 }, (_, i) => (i % 2 ? 'grp_new' : 'wrld_new') + i);
		get.mockResolvedValueOnce([{ id: ids[0], name: 'Stored' }]).mockResolvedValueOnce(ids.slice(1, 19).map((id) => ({ id, name: 'Name of ' + id, imageUrl: 'picture' })));
		const names = await Promise.all(ids.map((id) => (id.startsWith('grp_') ? groupNames : worldNames).load(id)));
		expect(names).toEqual(['Stored', ...ids.slice(1, 19).map((id) => 'Name of ' + id), undefined]);
		expect(get.mock.calls).toEqual([
			['/1/locations/labels', { ids: ids.join(',') }],
			['/1/locations/labels', { ids: ids.slice(1).join(','), refresh: true, account: 'usr_me' }]
		]);
		expect(groupNames.image('grp_new1')).toBe('picture');
	});

	test('a failed page does not fan out into VRChat refreshes', async () => {
		get.mockRejectedValue(new Error('offline'));
		await Promise.all(Array.from({ length: 51 }, (_, i) => worldNames.load('wrld_page' + i)));
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('two pages of misses never multiply the server refresh concurrency', async () => {
		const first = Promise.withResolvers<never[]>();
		let calls = 0;
		get.mockImplementation((_path, query) => query.refresh && ++calls === 1 ? first.promise : Promise.resolve([]));
		const loads = Array.from({ length: 51 }, (_, i) => worldNames.load('wrld_missing_batch' + i));
		await vi.waitFor(() => expect(get).toHaveBeenCalledTimes(3));
		expect(calls).toBe(1);
		first.resolve([]);
		await Promise.all(loads);
		expect(calls).toBe(2);
	});

	test('no world (private, offline) asks nobody, and an unknown one is asked once', async () => {
		expect(await worldNames.load('')).toBeUndefined();
		expect(get).not.toHaveBeenCalled();
		get.mockResolvedValueOnce([]).mockRejectedValue(new Error('not found'));
		expect(await worldNames.load('wrld_gone')).toBeUndefined();
		expect(await worldNames.load('wrld_gone')).toBeUndefined();
		// Ours, then VRChat's through the server: once each, never again.
		expect(get).toHaveBeenCalledTimes(2);
	});
});
