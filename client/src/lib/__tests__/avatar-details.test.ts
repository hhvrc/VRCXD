import { beforeEach, describe, expect, test, vi } from 'vitest';

type Call = { method: string; path: string; body?: unknown };
const calls = vi.hoisted(() => [] as Call[]);
// What the fake server answers; a path in `fails` is refused, and one mapped to undefined is a 404.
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

const { AvatarDetails } = await import('../avatars/avatar-details.svelte.js');

// The avatar pop-up's module: the original's AvatarDialog (showAvatarDialog and its commands),
// loaded from the stored row and VRChat's answer, with a status for each part that was asked.
const base = '/1/accounts/usr_me/avatars/avtr_1';
const stored = { id: 'avtr_1', name: 'Stored name', createdAt: 'c', updatedAt: 'u', performancePc: 'Good', authorId: 'usr_me' };
const live = { id: 'avtr_1', name: 'Live name', authorId: 'usr_me', releaseStatus: 'public', unityPackages: [] };

function details() {
	return new AvatarDetails(() => 'usr_me');
}

beforeEach(() => {
	calls.length = 0;
	server.fails.clear();
	server.delays = {};
	server.routes = {
		'/1/avatars/avtr_1': stored,
		[`${base}/details`]: { avatar: live, isBlocked: true, isCurrent: false, timeSpentMs: 5000 },
		[`${base}/file-analysis`]: { standalonewindows: { fileSize: 2048 } },
		[base]: {},
		[`${base}/block`]: {},
		[`${base}/fallback`]: {},
		[`${base}/impostor`]: {},
		[`${base}/select`]: {}
	};
	toast.success.mockClear();
	toast.error.mockClear();
	userDialog.setLabel.mockClear();
	userDialog.back.mockClear();
});

describe('loading', () => {
	test('live builds supersede stored ratings and only the last impostor supplies its version', async () => {
		const d = details();
		server.routes[`${base}/details`] = { avatar: { ...live, performance: { android: 'Good' }, unityPackages: [
			{ platform: 'android', variant: 'impostor', impostorizerVersion: '1' },
			{ platform: 'standalonewindows', variant: 'standard' },
			{ platform: 'android', variant: 'impostor', impostorizerVersion: '2' },
			{ platform: 'ios', variant: 'security' }
		] } };
		await d.load('avtr_1');
		expect([...d.platforms]).toEqual(['standalonewindows', 'ios']);
		expect(d.impostor?.impostorizerVersion).toBe('2');

		server.routes[`${base}/details`] = { avatar: { ...live, unityPackages: [
			{ variant: 'impostor', impostorizerVersion: '1' }, { variant: 'impostor' }
		] } };
		await d.load('avtr_1');
		expect(d.impostor).toBeDefined();
		expect(d.impostor?.impostorizerVersion).toBeUndefined();
	});

	test('stored platforms and impostor version yield to an empty live package list', async () => {
		const d = details();
		server.routes['/1/avatars/avtr_1'] = { ...stored, platforms: ['ios'], impostorVersion: '3' };
		server.fails.add(`${base}/details`);
		await d.load('avtr_1');
		expect([...d.platforms]).toEqual(['ios']);
		expect(d.impostor?.impostorizerVersion).toBe('3');
		server.fails.clear();
		await d.load('avtr_1');
		expect(d.platforms.size).toBe(0);
		expect(d.impostor).toBeUndefined();
	});

	test('shows VRChat\'s answer over the stored row, with every part loaded', async () => {
		const d = details();
		await d.load('avtr_1');
		await d.whenAnalysed();

		expect(d.avatar?.name).toBe('Live name');
		expect(d.isBlocked).toBe(true);
		expect(d.timeSpentMs).toBe(5000);
		expect(d.parts).toEqual({ stored: 'loaded', live: 'loaded', files: 'loaded' });
		expect(d.fileAnalysis.standalonewindows?._fileSize).toBe('2.00 KB');
		expect(d.loadError).toBe('');
		expect(userDialog.setLabel).toHaveBeenCalledWith('avtr_1', 'Live name');
	});

	test('a refused live read shows the stored row and says the live part failed', async () => {
		server.fails.add(`${base}/details`);
		const d = details();
		await d.load('avtr_1');

		expect(d.avatar?.name).toBe('Stored name');
		expect([...d.platforms]).toEqual(['standalonewindows']);
		expect(d.parts.live).toBe('failed');
		expect(d.parts.stored).toBe('loaded');
		expect(d.liveError).toBe(`${base}/details failed`);
		expect(d.loadError).toBe('');
	});

	test('an avatar VRChat hides and the server never saw is absent, not failed', async () => {
		delete server.routes['/1/avatars/avtr_1'];
		server.routes[`${base}/details`] = { avatar: null, isBlocked: false, isCurrent: false, timeSpentMs: 0 };
		const d = details();
		await d.load('avtr_1');

		expect(d.avatar).toBeUndefined();
		expect(d.parts.live).toBe('absent');
		expect(d.parts.stored).toBe('absent');
		expect(d.loadError).toBe('VRChat will not show this avatar, and the server has never seen it.');
	});

	test('a refused live read with nothing stored says why instead of "never seen"', async () => {
		delete server.routes['/1/avatars/avtr_1'];
		server.fails.add(`${base}/details`);
		const d = details();
		await d.load('avtr_1');

		expect(d.avatar).toBeUndefined();
		expect(d.parts.live).toBe('failed');
		expect(d.loadError).toBe(`${base}/details failed`);
	});

	test('a failed file analysis is a failed part and the avatar still shows', async () => {
		server.fails.add(`${base}/file-analysis`);
		const d = details();
		await d.load('avtr_1');
		await d.whenAnalysed();

		expect(d.avatar?.name).toBe('Live name');
		expect(d.parts.files).toBe('failed');
		expect(d.filesError).toBe(`${base}/file-analysis failed`);
		expect(d.fileAnalysis).toEqual({});
	});

	test('a bundle VRChat has no analysis for is absent', async () => {
		server.routes[`${base}/file-analysis`] = {};
		const d = details();
		await d.load('avtr_1');
		await d.whenAnalysed();
		expect(d.parts.files).toBe('absent');
	});

	test('an answer for an avatar that was left meanwhile is dropped', async () => {
		let release!: () => void;
		server.delays[`${base}/details`] = new Promise((resolve) => (release = resolve));
		const d = details();
		const first = d.load('avtr_1');
		d.open('avtr_2');
		release();
		await first;

		expect(d.avatar).toBeUndefined();
		expect(userDialog.setLabel).not.toHaveBeenCalledWith('avtr_1', expect.anything());
	});

	test('a reload keeps what is shown until the answer replaces it', async () => {
		const d = details();
		await d.load('avtr_1');
		server.routes[`${base}/details`] = { avatar: { ...live, name: 'Renamed' }, isBlocked: false, isCurrent: true, timeSpentMs: 0 };
		await d.load('avtr_1');

		expect(d.avatar?.name).toBe('Renamed');
		expect(d.isCurrent).toBe(true);
	});
});

describe('actions', () => {
	async function opened() {
		const d = details();
		d.open('avtr_1');
		await vi.waitFor(() => expect(d.avatar).toBeDefined());
		await vi.waitFor(() => expect(d.parts.files).toBe('loaded'));
		calls.length = 0;
		return d;
	}
	const writes = () => calls.filter((c) => c.method !== 'GET').map((c) => `${c.method} ${c.path.replace(base, '')}`);

	test('block and unblock ask first, then call VRChat and say so', async () => {
		const d = await opened();
		d.block();
		expect(writes()).toEqual([]);
		expect(d.actions.confirming?.command).toBe('Block Avatar');
		await d.actions.confirming!.run();
		expect(writes()).toEqual(['POST /block']);
		expect(toast.success).toHaveBeenCalledWith('Avatar blocked');

		d.unblock();
		await d.actions.confirming!.run();
		expect(writes()).toEqual(['POST /block', 'DELETE /block']);
	});

	// A public Quest fallback can belong to another author.
	test('upstream #279 select a public fallback avatar owned by someone else', async () => {
		server.routes[`${base}/details`] = { avatar: { ...live, authorId: 'usr_other', tags: ['author_quest_fallback'] } };
		const d = await opened();
		d.selectFallback();
		await d.actions.confirming!.run();
		expect(calls.filter((c) => c.method !== 'GET')).toEqual([{ method: 'POST', path: `${base}/fallback`, body: undefined }]);
		expect(toast.success).toHaveBeenCalledWith('Fallback avatar changed');
	});

	// An author should be able to change the release status in both directions.
	test('upstream #46 change an uploaded avatar between private and public', async () => {
		const d = await opened();
		d.setReleaseStatus('private');
		await d.actions.confirming!.run();
		d.setReleaseStatus('public');
		await d.actions.confirming!.run();

		expect(calls.filter((c) => c.method !== 'GET')).toEqual([
			{ method: 'PUT', path: base, body: { releaseStatus: 'private' } },
			{ method: 'PUT', path: base, body: { releaseStatus: 'public' } }
		]);
		expect(toast.success.mock.calls.map((c) => c[0])).toEqual(['Avatar updated to private', 'Avatar updated to public']);
	});

	test('rename and change description prompt with the current value and save what was typed', async () => {
		const d = await opened();
		d.rename();
		expect(d.actions.prompting?.value).toBe('Live name');
		await d.actions.prompting!.run('New name');
		d.changeDescription();
		await d.actions.prompting!.run('New text');

		expect(calls.filter((c) => c.method === 'PUT').map((c) => c.body)).toEqual([{ name: 'New name' }, { description: 'New text' }]);
		expect(toast.success.mock.calls.map((c) => c[0])).toEqual(['Avatar renamed', 'Avatar description changed']);
	});

	test('upstream #1048 #1057 deleting and regenerating an impostor refresh the avatar', async () => {
		const d = await opened();
		d.createImpostor();
		await d.actions.confirming!.run();
		const refreshes = () => calls.filter((c) => c.path === `${base}/details`).length;
		const beforeDelete = refreshes();
		d.deleteImpostor();
		await d.actions.confirming!.run();
		expect(refreshes()).toBe(beforeDelete + 1);
		d.regenerateImpostor();
		await d.actions.confirming!.run();
		expect(refreshes()).toBe(beforeDelete + 2);

		expect(writes()).toEqual(['POST /impostor', 'DELETE /impostor', 'DELETE /impostor', 'POST /impostor']);
		expect(toast.success.mock.calls.map((c) => c[0])).toEqual(['Imposter queued for creation', 'Imposter deleted', 'Imposter deleted and queued for creation']);
	});

	test('select changes the avatar and reloads', async () => {
		const d = await opened();
		await d.select();
		expect(calls.map((c) => `${c.method} ${c.path.replace(base, '')}`)).toContain('POST /select');
		expect(toast.success).toHaveBeenCalledWith('Avatar changed');
		expect(calls.some((c) => c.path === `${base}/details`)).toBe(true);
	});

	test('deleting steps back, and a refused delete stays and says why', async () => {
		const d = await opened();
		d.remove();
		await d.actions.confirming!.run();
		expect(writes()).toEqual(['DELETE ']);
		expect(userDialog.back).toHaveBeenCalledTimes(1);
		expect(toast.success).toHaveBeenCalledWith('Avatar deleted');

		userDialog.back.mockClear();
		server.fails.add(base);
		d.remove();
		await d.actions.confirming!.run();
		expect(userDialog.back).not.toHaveBeenCalled();
		expect(d.actions.error).toBe(`${base} failed`);
	});
});
