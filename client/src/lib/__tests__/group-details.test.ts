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
		const route = server.routes[path];
		return typeof route === 'function' ? route(body) : route;
	};
	return {
		...actual,
		api: {
			get: vi.fn((path: string, query?: unknown) => answer('GET', path, query)),
			post: vi.fn((path: string, body?: unknown) => answer('POST', path, body)),
			put: vi.fn((path: string, body?: unknown) => answer('PUT', path, body)),
			patch: vi.fn((path: string, body?: unknown) => answer('PATCH', path, body)),
			delete: vi.fn((path: string) => answer('DELETE', path))
		}
	};
});
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));
const userDialog = vi.hoisted(() => ({ setLabel: vi.fn(), close: vi.fn() }));
vi.mock('../people/user-dialog.svelte.js', () => ({ userDialog }));
const friends = vi.hoisted(() => ({ list: [] as unknown[], fail: false }));
vi.mock('../people/sidebar-data.svelte.js', () => ({
	sidebarData: { get friends() { return friends.list; }, ensureFriends: () => (friends.fail ? Promise.reject(new Error('friends failed')) : Promise.resolve(friends.list)) }
}));

const { GroupDetails } = await import('../groups/group-details.svelte.js');

// The group pop-up's module: the original's GroupDialog (showGroupDialog and its commands), loaded
// from the details answer and the parts around it, each with a status.
const base = '/1/accounts/usr_me/groups/grp_1';
const group = { id: 'grp_1', name: 'The Group', description: 'd', ownerId: 'usr_boss', membershipStatus: 'member', memberCount: 5, myMember: { permissions: [] } };

function details() {
	return new GroupDetails(() => 'usr_me');
}

beforeEach(() => {
	calls.length = 0;
	server.fails.clear();
	server.delays = {};
	friends.list = [{ userId: 'usr_f', location: 'wrld_1:123' }];
	friends.fail = false;
	server.routes = {
		[`${base}/details`]: { group, instances: { instances: [{ location: 'wrld_1:1', memberCount: 2 }] }, joinCount: 4, lastVisit: '2026-01-01T00:00:00Z' },
		[`${base}/posts`]: { posts: [{ id: 'grp_p1', groupId: 'grp_1', title: 'T', text: 'x' }], total: 1 },
		[`${base}/calendar`]: [{ id: 'cal_1', ownerId: 'grp_1', title: 'Party', description: '', startsAt: 'a', endsAt: 'b' }],
		'/1/accounts/usr_me/languages': { eng: 'English' },
		[`${base}/members/usr_me`]: {},
		[`${base}/representation`]: {},
		[`${base}/request`]: {},
		[`${base}/leave`]: {},
		[`${base}/transfer`]: {},
		[`${base}/block`]: {},
		[`${base}/membership`]: {},
		[base]: {},
		[`${base}/join`]: { membershipStatus: 'member' },
		'/1/accounts/usr_me/calendar/grp_1/cal_1/follow': { id: 'cal_1', userInterest: { isFollowing: true } },
		[`${base}/posts/grp_p1`]: {}
	};
	toast.success.mockClear();
	toast.error.mockClear();
	userDialog.setLabel.mockClear();
	userDialog.close.mockClear();
});

async function opened(d = details()) {
	d.open('grp_1');
	await vi.waitFor(() => expect(calls.some((c) => c.path === `${base}/calendar`) && calls.some((c) => c.path === `${base}/posts`)).toBe(true));
	await new Promise((resolve) => setTimeout(resolve, 5));
	return d;
}

describe('loading', () => {
	test('shows the group with its rooms, friends, posts and calendar, each part loaded', async () => {
		const d = await opened();

		expect(d.group?.name).toBe('The Group');
		expect(d.rooms).toHaveLength(1);
		expect(d.friends).toHaveLength(1);
		friends.list = [];
		expect(d.friends).toHaveLength(0);
		expect(d.joinCount).toBe(4);
		expect(d.posts?.map((p) => p.id)).toEqual(['grp_p1']);
		expect(d.calendar.map((e) => e.id)).toEqual(['cal_1']);
		expect(d.parts).toEqual({ details: 'loaded', friends: 'loaded', posts: 'loaded', calendar: 'loaded' });
		expect(d.loadError).toBe('');
		expect(d.inGroup).toBe(true);
		expect(d.isOwner).toBe(false);
		expect(userDialog.setLabel).toHaveBeenCalledWith('grp_1', 'The Group');
		await vi.waitFor(() => expect(d.languageNames).toEqual({ eng: 'English' }));
	});

	test('reads every page of posts, 100 at a time, as the original does', async () => {
		const d = details();
		const page = (from: number) => Array.from({ length: 100 }, (_, i) => ({ id: `grp_p${from + i}`, groupId: 'grp_1', title: 't', text: 'x' }));
		let served = 0;
		server.routes[`${base}/posts`] = (query: { offset: number }) => {
			served++;
			return { posts: query.offset === 0 ? page(0) : page(100).slice(0, 20), total: 120 };
		};
		d.open('grp_1');
		await vi.waitFor(() => expect(d.parts.posts).toBe('loaded'));

		expect(served).toBe(2);
		expect(d.posts).toHaveLength(120);
		expect(calls.filter((c) => c.path === `${base}/posts`).map((c) => c.body)).toEqual([
			{ n: 100, offset: 0 },
			{ n: 100, offset: 100 }
		]);
	});

	test('a refused details read is the load error and the status, and nothing else is claimed', async () => {
		server.fails.add(`${base}/details`);
		const d = details();
		await d.load('grp_1');

		expect(d.group).toBeUndefined();
		expect(d.parts.details).toBe('failed');
		expect(d.loadError).toBe(`${base}/details failed`);
	});

	test('upstream #1992 posts and calendar do not wait for the group', async () => {
		server.delays[`${base}/details`] = new Promise(() => {});
		const d = await opened();

		expect(d.posts?.map((p) => p.id)).toEqual(['grp_p1']);
		expect(d.calendar.map((e) => e.id)).toEqual(['cal_1']);
	});

	test('upstream #1992 a group seen before shows at once, and goes if the read then fails', async () => {
		const d = await opened();
		let release!: () => void;
		server.delays[`${base}/details`] = new Promise((resolve) => (release = resolve));
		server.fails.add(`${base}/details`);
		expect(d.rooms).toHaveLength(1);
		d.open('grp_1');
		expect(d.group?.name).toBe('The Group');
		expect(d.joinCount).toBe(0);
		expect(d.lastVisit).toBeUndefined();
		expect(d.rooms).toEqual([]);

		release();
		await vi.waitFor(() => expect(d.loadError).toBe(`${base}/details failed`));
		expect(d.group).toBeUndefined();
	});

	test('upstream #1992 the announcement shows from the first page of posts', async () => {
		let release!: () => void;
		const held = new Promise<void>((resolve) => (release = resolve));
		server.routes[`${base}/posts`] = (query: { offset: number }) => {
			const posts = [{ id: `grp_p${query.offset}`, groupId: 'grp_1', title: 't', text: 'x' }];
			// Holds the pages asked for after this one.
			if (!query.offset) server.delays[`${base}/posts`] = held;
			return { posts, total: 250 };
		};
		const d = details();
		d.open('grp_1');
		await vi.waitFor(() => expect(d.posts?.[0]?.id).toBe('grp_p0'));
		release();
		await vi.waitFor(() => expect(d.posts).toHaveLength(3));
	});

	test('a failed friend list, calendar and posts read are failed, not absent, and the group still shows', async () => {
		friends.fail = true;
		server.fails.add(`${base}/calendar`);
		server.fails.add(`${base}/posts`);
		const d = await opened();

		expect(d.group?.name).toBe('The Group');
		expect(d.parts).toEqual({ details: 'loaded', friends: 'failed', posts: 'failed', calendar: 'failed' });
		expect(d.errors.friends).toBe('friends failed');
		expect(d.errors.calendar).toBe(`${base}/calendar failed`);
		expect(d.postsError).toBe(`${base}/posts failed`);
		expect(d.posts).toEqual([]);
		expect(d.calendar).toEqual([]);
		expect(d.loadError).toBe('');
	});

	test('a group with no posts and no events has absent parts', async () => {
		server.routes[`${base}/posts`] = { posts: [], total: 0 };
		server.routes[`${base}/calendar`] = [];
		const d = await opened();

		expect(d.parts.posts).toBe('absent');
		expect(d.parts.calendar).toBe('absent');
		expect(d.posts).toEqual([]);
	});

	test('a slower answer for a group that is no longer open does not replace the new one', async () => {
		let release!: () => void;
		server.delays[`${base}/details`] = new Promise((resolve) => (release = resolve));
		server.routes['/1/accounts/usr_me/groups/grp_2/details'] = { group: { ...group, id: 'grp_2', name: 'Second' }, joinCount: 0 };
		server.routes['/1/accounts/usr_me/groups/grp_2/posts'] = { posts: [], total: 0 };
		server.routes['/1/accounts/usr_me/groups/grp_2/calendar'] = [];
		const d = details();
		d.open('grp_1');
		d.open('grp_2');
		await vi.waitFor(() => expect(d.group?.name).toBe('Second'));
		release();
		await new Promise((resolve) => setTimeout(resolve, 10));

		expect(d.group?.name).toBe('Second');
		expect(userDialog.setLabel).not.toHaveBeenCalledWith('grp_1', expect.anything());
	});

	test('open clears what the last group showed', async () => {
		const d = await opened();
		server.delays['/1/accounts/usr_me/groups/grp_new/details'] = new Promise(() => {});
		d.open('grp_new');

		expect(d.group).toBeUndefined();
		expect(d.posts).toBeUndefined();
		expect(d.calendar).toEqual([]);
	});

	test('sanitizes the name, description and rules of the group and its roles', async () => {
		server.routes[`${base}/details`] = { group: { ...group, name: 'A   B  ', roles: [{ id: 'grol_1', name: 'R   S ', order: 1 }] }, joinCount: 0 };
		const d = await opened();

		expect(d.group?.name).toBe('A B');
		expect(d.group?.roles?.[0]?.name).toBe('R S');
	});
});

describe('commands', () => {
	test('a member change is PUT to the account\'s membership, says so and loads the group again', async () => {
		const d = await opened();
		calls.length = 0;
		d.setSubscribed(true);
		await vi.waitFor(() => expect(calls.some((c) => c.path === `${base}/details`)).toBe(true));

		expect(calls[0]).toEqual({ method: 'PUT', path: `${base}/members/usr_me`, body: { isSubscribedToAnnouncements: true } });
		expect(toast.success).toHaveBeenCalledWith('Group subscription updated');
	});

	test('visibility and event announcements say their own messages', async () => {
		const d = await opened();
		d.setVisibility('friends');
		await vi.waitFor(() => expect(toast.success).toHaveBeenCalledWith('Group visibility updated'));
		d.setEventAnnouncements(false);
		await vi.waitFor(() => expect(toast.success).toHaveBeenCalledWith('Group event announcements updated'));

		expect(calls.filter((c) => c.method === 'PUT').map((c) => c.body)).toEqual([{ visibility: 'friends' }, { isSubscribedToEventAnnouncements: false }]);
	});

	test('representing and cancelling a join request go to their endpoints', async () => {
		const d = await opened();
		calls.length = 0;
		d.setRepresenting(true);
		await vi.waitFor(() => expect(d.actions.busy).toBe(false));
		d.cancelJoinRequest();
		await vi.waitFor(() => expect(calls.some((c) => c.method === 'DELETE')).toBe(true));

		expect(calls.find((c) => c.path === `${base}/representation`)).toEqual({ method: 'PUT', path: `${base}/representation`, body: { isRepresenting: true } });
		expect(calls.some((c) => c.method === 'DELETE' && c.path === `${base}/request`)).toBe(true);
	});

	test('joining says what VRChat reports back: joined, or requested', async () => {
		const d = await opened();
		d.join();
		await vi.waitFor(() => expect(toast.success).toHaveBeenCalledWith('Group joined'));
		server.routes[`${base}/join`] = { membershipStatus: 'requested' };
		d.join();
		await vi.waitFor(() => expect(toast.success).toHaveBeenCalledWith('Group join request sent'));
	});

	test('a failed command is the actions error and does not reload', async () => {
		const d = await opened();
		server.fails.add(`${base}/members/usr_me`);
		calls.length = 0;
		d.setVisibility('hidden');
		await vi.waitFor(() => expect(d.actions.error).toBe(`${base}/members/usr_me failed`));

		expect(calls.map((c) => c.method)).toEqual(['PUT']);
		expect(toast.success).not.toHaveBeenCalled();
	});

	test('leaving asks first, then POSTs leave and loads the group again', async () => {
		const d = await opened();
		d.leave();
		expect(d.actions.confirming?.destructive).toBe(true);
		expect(d.actions.confirming?.description).not.toContain('The Group');
		calls.length = 0;
		await d.actions.confirming?.run();

		expect(calls[0]).toEqual({ method: 'POST', path: `${base}/leave`, body: undefined });
		expect(calls.some((c) => c.path === `${base}/details`)).toBe(true);
		expect(userDialog.close).not.toHaveBeenCalled();
	});

	test('the sole owner deletes the group instead and the pop-up closes, with no reload', async () => {
		server.routes[`${base}/details`] = { group: { ...group, ownerId: 'usr_me', memberCount: 1 }, joinCount: 0 };
		const d = await opened();
		d.leave();
		expect(d.actions.confirming?.description).toContain('The Group');
		calls.length = 0;
		await d.actions.confirming?.run();

		expect(calls).toEqual([{ method: 'DELETE', path: base, body: undefined }]);
		expect(userDialog.close).toHaveBeenCalledOnce();
	});

	test('cancelling a transfer, blocking and unblocking ask first and use their endpoints', async () => {
		const d = await opened();
		for (const [run, method, path] of [
			[() => d.cancelTransfer(), 'DELETE', `${base}/transfer`],
			[() => d.block(), 'POST', `${base}/block`],
			[() => d.unblock(), 'DELETE', `${base}/membership`]
		] as const) {
			calls.length = 0;
			run();
			expect(calls).toEqual([]);
			await d.actions.confirming?.run();
			expect(calls[0]).toMatchObject({ method, path });
		}
		expect(toast.success).toHaveBeenCalledWith('Group transfer cancelled');
	});

	test('following an event updates it in the calendar, and a refusal is a toast', async () => {
		const d = await opened();
		await d.followEvent(d.calendar[0]!);
		expect(d.calendar[0]?.userInterest?.isFollowing).toBe(true);
		expect(d.calendar[0]?.title).toBe('Party');
		expect(calls.at(-1)?.body).toEqual({ isFollowing: true });

		server.fails.add('/1/accounts/usr_me/calendar/grp_1/cal_1/follow');
		await d.followEvent(d.calendar[0]!);
		expect(toast.error).toHaveBeenCalledWith('/1/accounts/usr_me/calendar/grp_1/cal_1/follow failed');
	});

	test('a saved post replaces its old copy or goes first, and a deleted one goes after its confirm', async () => {
		const d = await opened();
		d.postSaved({ id: 'grp_p1', groupId: 'grp_1', title: 'Edited', text: 'y' });
		d.postSaved({ id: 'grp_p2', groupId: 'grp_1', title: 'New', text: 'z' });
		expect(d.posts?.map((p) => [p.id, p.title])).toEqual([
			['grp_p2', 'New'],
			['grp_p1', 'Edited']
		]);

		calls.length = 0;
		d.deletePost(d.posts![1]!);
		await d.actions.confirming?.run();
		expect(calls).toEqual([{ method: 'DELETE', path: `${base}/posts/grp_p1`, body: undefined }]);
		expect(d.posts?.map((p) => p.id)).toEqual(['grp_p2']);
	});

	test('the calendar loads again on its own, as when an event is saved elsewhere', async () => {
		const d = await opened();
		server.routes[`${base}/calendar`] = [];
		await d.loadCalendar('grp_1');

		expect(d.calendar).toEqual([]);
		expect(d.parts.calendar).toBe('absent');
	});
});
