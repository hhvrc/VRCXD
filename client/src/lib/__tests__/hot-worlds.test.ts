import { beforeEach, expect, test, vi } from 'vitest';

const server = vi.hoisted(() => ({ calls: [] as { path: string; query?: unknown }[], answer: (() => undefined) as (path: string) => unknown }));
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: {
		get: vi.fn(async (path: string, query?: unknown) => {
			server.calls.push({ path, query });
			return server.answer(path);
		})
	}
}));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => rest, vrchatAuth: { ownerUserId: 'usr_me' } }));

const { HotWorldsView } = await import('../activity/hot-worlds.svelte.js');

const world = { worldId: 'wrld_a', worldName: 'Club', visitCount: 9, uniqueFriends: 3, lastVisited: '', trend: 'rising' };
const groups = ['a', 'b', 'c'].map((id, i) => ({ groupId: `grp_${id}`, groupName: id, uniqueFriends: 5 - i, memberCount: 2 - i, visitCount: 7 }));

beforeEach(() => {
	server.calls.length = 0;
	server.answer = (path) => {
		if (path === '/hot-worlds') return [world];
		if (path === '/popular-groups') return groups;
		return [{ userId: 'usr_a', displayName: 'Alice', isMember: true, visitCount: 0 }];
	};
});

// Finding out which groups friends share meant opening every friend's groups.
test('upstream #1739 #1980 the Groups view ranks groups and lists the friends in the one picked', async () => {
	const view = new HotWorldsView();
	await view.load();
	expect(view.items).toEqual([{ id: 'wrld_a', name: 'Club', uniqueFriends: 3, visitCount: 9, trend: 'rising' }]);
	await view.setMode('groups');
	expect(view.columns.map((column) => column.map((g) => [g.rank, g.id]))).toEqual([[[1, 'grp_a'], [2, 'grp_b']], [[3, 'grp_c']]]);
	expect(view.items[0]).toEqual({ id: 'grp_a', name: 'a', uniqueFriends: 5, memberCount: 2, visitCount: 7 });

	await view.open(view.columns[0][0]);
	expect(view.friends).toEqual([{ userId: 'usr_a', displayName: 'Alice', isMember: true, visitCount: 0 }]);
	expect(server.calls.map((c) => c.path)).toEqual(['/hot-worlds', '/popular-groups', '/popular-groups/grp_a/friends']);
	// A visit counts over the days picked, for the ranking and for who is in it alike.
	await view.setDays(90);
	await view.open(view.columns[0][0]);
	expect(server.calls.slice(1).map((c) => c.query)).toEqual([{ days: 30, limit: 20 }, { days: 30 }, { days: 90, limit: 20 }, { days: 90 }]);
	await view.setMode('worlds');
	expect([view.selected, view.friends]).toEqual([null, []]);
});

test('an answer for the ranking or the row left behind is dropped', async () => {
	const view = new HotWorldsView();
	let finish = (_: unknown) => {};
	const late = () => new Promise((resolve) => (finish = resolve));
	const normal = server.answer;

	server.answer = late;
	const slow = view.load();
	server.answer = normal;
	await view.setMode('groups');
	finish([world]);
	await slow;
	expect(view.items.map((g) => g.id)).toEqual(['grp_a', 'grp_b', 'grp_c']);
	expect(view.loading).toBe(false);

	server.answer = late;
	const slowFriends = view.open(view.columns[0][0]);
	server.answer = () => [];
	await view.open(view.columns[0][1]);
	finish([{ userId: 'usr_late', displayName: 'Late' }]);
	await slowFriends;
	expect(view.friends).toEqual([]);
});

test('a ranking that fails says why and shows no older rows', async () => {
	const view = new HotWorldsView();
	await view.load();
	server.answer = () => { throw new Error('down'); };
	await view.setDays(7);
	expect([view.error, view.items, view.loading]).toEqual(['down', [], false]);
	expect(server.calls.at(-1)?.query).toEqual({ days: 7, limit: 20 });
});
