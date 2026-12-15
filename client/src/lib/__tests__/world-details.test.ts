import { beforeEach, describe, expect, test, vi } from 'vitest';

type Call = { method: string; path: string; body?: unknown };
const calls = vi.hoisted(() => [] as Call[]);
// What the fake server answers; a path in `fails` is refused, and one not in `routes` is a 404.
const server = vi.hoisted(() => ({
	routes: {} as Record<string, unknown>,
	fails: new Set<string>(),
	delays: {} as Record<string, Promise<void>>
}));

vi.mock('../api/client.js', async (original) => {
	const actual = await original<typeof import('../api/client.js')>();
	const answer = async (method: string, path: string, body?: unknown) => {
		calls.push({ method, path, body });
		await server.delays[path];
		if (server.fails.has(path)) throw new actual.ApiError(500, undefined, `${path} failed`);
		if (!(path in server.routes)) throw new actual.ApiError(404, undefined, 'Not found');
		return server.routes[path];
	};
	return {
		...actual,
		api: {
			get: vi.fn((path: string) => answer('GET', path)),
			post: vi.fn((path: string, body?: unknown) => answer('POST', path, body)),
			put: vi.fn((path: string, body?: unknown) => answer('PUT', path, body)),
			patch: vi.fn((path: string, body?: unknown) => answer('PATCH', path, body)),
			delete: vi.fn((path: string) => answer('DELETE', path))
		}
	};
});
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));
const userDialog = vi.hoisted(() => ({ setLabel: vi.fn(), back: vi.fn() }));
vi.mock('../people/user-dialog.svelte.js', () => ({ userDialog }));
const friends = vi.hoisted(() => ({ list: [] as unknown[], fail: false }));
vi.mock('../people/sidebar-data.svelte.js', () => ({
	sidebarData: { ensureFriends: () => (friends.fail ? Promise.reject(new Error('friends failed')) : Promise.resolve(friends.list)) }
}));
const launch = vi.hoisted(() => ({ createAndSelfInvite: vi.fn(async () => 'invited'), canOpenInGame: vi.fn(() => false) }));
vi.mock('../instances/instance-launch.svelte.js', () => launch);

const { WorldDetails } = await import('../worlds/world-details.svelte.js');

// The world pop-up's module: the original's WorldDialog (showWorldDialog and its commands), loaded
// from the stored row, VRChat's answer and the parts around it, each with a status.
const base = '/1/accounts/usr_me/worlds/wrld_1';
const stored = { id: 'wrld_1', name: 'Stored name', createdAt: 'c', updatedAt: 'u', isStub: false, authorId: 'usr_me' };
const live = { id: 'wrld_1', name: 'Live name', authorId: 'usr_me', tags: [], previewYoutubeId: 'abcdefghijk' };

function details() {
	return new WorldDetails(() => 'usr_me');
}

beforeEach(() => {
	calls.length = 0;
	server.fails.clear();
	server.delays = {};
	friends.list = [{ userId: 'usr_f', location: 'wrld_1:123' }];
	friends.fail = false;
	server.routes = {
		'/1/worlds/wrld_1': stored,
		[`${base}/live`]: live,
		[`${base}/stats`]: { visitCount: 3, timeSpentMs: 1000 },
		[`${base}/persist`]: true,
		[`${base}/file-analysis`]: { standalonewindows: { fileSize: 2048 } },
		'/1/accounts': [{ userId: 'usr_me', homeLocation: 'wrld_1' }],
		[base]: {},
		[`${base}/publish`]: {},
		'/1/accounts/usr_me/home': {},
		'/1/accounts/usr_me/home/wrld_1': {}
	};
	toast.success.mockClear();
	toast.error.mockClear();
	userDialog.setLabel.mockClear();
	userDialog.back.mockClear();
	launch.createAndSelfInvite.mockClear();
	launch.canOpenInGame.mockReturnValue(false);
});

describe('loading', () => {
	test('shows VRChat\'s answer over the stored row, with every part loaded', async () => {
		const d = details();
		await d.load('wrld_1');
		await d.whenAnalysed();

		expect(d.world?.name).toBe('Live name');
		expect(d.stats?.visitCount).toBe(3);
		expect(d.friends).toHaveLength(1);
		expect(d.homeLocation).toBe('wrld_1');
		expect(d.isHome).toBe(true);
		expect(d.hasPersistData).toBe(true);
		expect(d.isAuthor).toBe(true);
		expect(d.parts).toEqual({ stored: 'loaded', live: 'loaded', stats: 'loaded', friends: 'loaded', home: 'loaded', persist: 'loaded', files: 'loaded' });
		expect(d.fileAnalysis.standalonewindows?._fileSize).toBe('2.00 KB');
		expect(d.loadError).toBe('');
		expect(userDialog.setLabel).toHaveBeenCalledWith('wrld_1', 'Live name');
	});

	test('a refused live read shows the stored row and says the live part failed', async () => {
		server.fails.add(`${base}/live`);
		const d = details();
		await d.load('wrld_1');

		expect(d.world?.name).toBe('Stored name');
		expect(d.parts.live).toBe('failed');
		expect(d.parts.stored).toBe('loaded');
		expect(d.errors.live).toBe(`${base}/live failed`);
		expect(d.loadError).toBe('');
	});

	test('a failed part is failed, not absent, and the world still shows', async () => {
		server.fails.add(`${base}/stats`);
		server.fails.add(`${base}/persist`);
		server.fails.add('/1/accounts');
		friends.fail = true;
		const d = details();
		await d.load('wrld_1');

		expect(d.world?.name).toBe('Live name');
		expect(d.parts).toMatchObject({ stats: 'failed', persist: 'failed', home: 'failed', friends: 'failed' });
		expect(d.errors.stats).toBe(`${base}/stats failed`);
		expect(d.hasPersistData).toBe(false);
		expect(d.friends).toEqual([]);
	});

	test('what VRChat and the server have nothing for is absent', async () => {
		server.routes[`${base}/live`] = null;
		server.routes[`${base}/persist`] = false;
		server.routes['/1/accounts'] = [{ userId: 'usr_me' }];
		const d = details();
		await d.load('wrld_1');

		expect(d.parts.live).toBe('absent');
		expect(d.parts.persist).toBe('absent');
		expect(d.parts.home).toBe('absent');
		expect(d.world?.name).toBe('Stored name');
	});

	test('a world nobody has, and a refused read, say why nothing shows', async () => {
		delete server.routes['/1/worlds/wrld_1'];
		server.routes[`${base}/live`] = null;
		const d = details();
		await d.load('wrld_1');
		expect(d.world).toBeUndefined();
		expect(d.loadError).not.toBe('');

		server.fails.add(`${base}/live`);
		const e = details();
		await e.load('wrld_1');
		expect(e.loadError).toBe(`${base}/live failed`);
	});

	test('a failed file analysis is a failed part and the world still shows', async () => {
		server.fails.add(`${base}/file-analysis`);
		const d = details();
		await d.load('wrld_1');
		await d.whenAnalysed();

		expect(d.world?.name).toBe('Live name');
		expect(d.parts.files).toBe('failed');
		expect(d.errors.files).toBe(`${base}/file-analysis failed`);
	});

	test('an answer for a world that was left meanwhile is dropped', async () => {
		let release!: () => void;
		server.delays[`${base}/live`] = new Promise((resolve) => (release = resolve));
		const d = details();
		const first = d.load('wrld_1');
		d.open('wrld_2');
		release();
		await first;

		expect(d.world).toBeUndefined();
		expect(d.stats).toBeUndefined();
		expect(userDialog.setLabel).not.toHaveBeenCalledWith('wrld_1', expect.anything());
	});

	test('a reload keeps what is shown until the answer replaces it', async () => {
		const d = details();
		await d.load('wrld_1');
		server.routes[`${base}/live`] = { ...live, name: 'Renamed' };
		await d.load('wrld_1');
		expect(d.world?.name).toBe('Renamed');
	});
});

describe('commands', () => {
	async function opened() {
		const d = details();
		d.open('wrld_1');
		await vi.waitFor(() => expect(d.parts.files).toBe('loaded'));
		await vi.waitFor(() => expect(d.parts.persist).toBe('loaded'));
		calls.length = 0;
		return d;
	}
	const writes = () => calls.filter((c) => c.method !== 'GET').map((c) => `${c.method} ${c.path}`);

	test('home commands ask first, then say what the original says', async () => {
		const d = await opened();
		d.resetHome();
		expect(writes()).toEqual([]);
		await d.actions.confirming!.run();
		expect(writes()).toEqual(['DELETE /1/accounts/usr_me/home']);
		expect(toast.success).toHaveBeenCalledWith('Home world has been reset');

		d.makeHome();
		await d.actions.confirming!.run();
		expect(writes()).toContain('PUT /1/accounts/usr_me/home/wrld_1');
		expect(toast.success).toHaveBeenCalledWith('Home world updated');
	});

	test('publish, unpublish and persistent data go where the original sends them', async () => {
		const d = await opened();
		d.publish();
		await d.actions.confirming!.run();
		d.unpublish();
		await d.actions.confirming!.run();
		d.deletePersistentData();
		await d.actions.confirming!.run();
		expect(writes()).toEqual([`PUT ${base}/publish`, `DELETE ${base}/publish`, `DELETE ${base}/persist`]);
		expect(toast.success).toHaveBeenCalledWith('World has been published');
		expect(toast.success).toHaveBeenCalledWith('World has been unpublished');
		expect(toast.success).toHaveBeenCalledWith('Persistent data has been deleted');
	});

	test('rename and the numeric prompts send the field, a number for capacities', async () => {
		const d = await opened();
		d.rename();
		expect(d.actions.prompting?.value).toBe('Live name');
		await d.actions.prompting!.run('New');
		d.changeCapacity();
		await d.actions.prompting!.run('40');
		d.changeRecommendedCapacity();
		await d.actions.prompting!.run('20');
		d.changeDescription();
		await d.actions.prompting!.run('text');
		expect(calls.filter((c) => c.method === 'PUT')).toEqual([
			{ method: 'PUT', path: base, body: { name: 'New' } },
			{ method: 'PUT', path: base, body: { capacity: 40 } },
			{ method: 'PUT', path: base, body: { recommendedCapacity: 20 } },
			{ method: 'PUT', path: base, body: { description: 'text' } }
		]);
		expect(toast.success).toHaveBeenCalledWith('World renamed');
	});

	test('the YouTube preview takes a link or an id, clears on empty and refuses the rest', async () => {
		const d = await opened();
		d.changePreview();
		expect(d.actions.prompting?.value).toBe('https://www.youtube.com/watch?v=abcdefghijk');
		await d.actions.prompting!.run('https://youtu.be/AAAAAAAAAAA');
		d.changePreview();
		await d.actions.prompting!.run('');
		expect(calls.filter((c) => c.method === 'PUT').map((c) => c.body)).toEqual([{ previewYoutubeId: 'AAAAAAAAAAA' }, { previewYoutubeId: '' }]);

		calls.length = 0;
		d.changePreview();
		await d.actions.prompting!.run('abcdefghijk');
		expect(writes()).toEqual([]);
		expect(d.actions.prompting).toBeUndefined();

		d.changePreview();
		await d.actions.prompting!.run('not a link at all');
		expect(writes()).toEqual([]);
		expect(d.actions.error).toBe('Invalid YouTube URL');
	});

	test('deleting the world steps back and does not reload; a refusal stays and shows', async () => {
		const d = await opened();
		d.remove();
		await d.actions.confirming!.run();
		expect(writes()).toEqual([`DELETE ${base}`]);
		expect(calls.some((c) => c.method === 'GET')).toBe(false);
		expect(userDialog.back).toHaveBeenCalledOnce();

		server.fails.add(base);
		d.remove();
		await d.actions.confirming!.run();
		expect(d.actions.error).toBe(`${base} failed`);
		expect(userDialog.back).toHaveBeenCalledOnce();
	});

	test('a successful write loads the world again', async () => {
		const d = await opened();
		d.publish();
		await d.actions.confirming!.run();
		expect(calls.some((c) => c.method === 'GET' && c.path === `${base}/live`)).toBe(true);
	});

	test('new instance and self invite says what happened by whether the game can open it', async () => {
		const d = await opened();
		await d.newInstanceAndInvite();
		expect(launch.createAndSelfInvite).toHaveBeenCalledWith('wrld_1');
		expect(toast.success).toHaveBeenCalledWith('Self invite sent');

		launch.canOpenInGame.mockReturnValue(true);
		await d.newInstanceAndInvite();
		expect(toast.success).toHaveBeenCalledWith('Opened in VRChat');
	});
});
