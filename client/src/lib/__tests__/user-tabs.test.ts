import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('#lib/api/client.js')>()), api: { get } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const registry = vi.hoisted(() => ({ read: vi.fn(), set: vi.fn() }));
vi.mock('#lib/agent/desktop.svelte.js', async (original) => ({ ...(await original<typeof import('#lib/agent/desktop.svelte.js')>()), agentCan: () => true }));
vi.mock('#lib/agent/agent.js', async (original) => ({ ...(await original<typeof import('#lib/agent/agent.js')>()), readRegistryKey: registry.read, setRegistryKey: registry.set }));

const { UserTabs } = await import('../components/details/user/user-tabs.svelte.js');

/** The user pop-up's tabs, showing whoever `shown.id` says. */
function tabs(userId: string) {
	const shown = { id: userId };
	const state = new UserTabs({ userId: () => shown.id, activeTab: () => 'avatars', friendNumbers: () => new Map(), actions: {} as never });
	return { shown, state };
}

const load = async (state: InstanceType<typeof UserTabs>) => {
	state.loadTab('avatars');
	await vi.waitFor(() => expect(state.lists.avatars.loading).toBe(false));
	return state.lists.avatars.rows;
};

// Braces: a function returned from a hook is run as its cleanup.
beforeEach(() => {
	get.mockReset();
});

// Another user's Created Avatars showed names with empty pictures for the avatars a remote avatar
// database knows of, when it sends a picture but no thumbnail.
describe('upstream #1870 remote avatar database pictures', () => {
	test('an avatar with only an imageUrl shows that picture, and a thumbnail wins where there is one', async () => {
		get.mockImplementation(async (path: string) =>
			path.endsWith('/search/avatars')
				? [
						{ id: 'avtr_full', name: 'Full', authorId: 'usr_other', thumbnailImageUrl: 'https://img/thumb', imageUrl: 'https://img/full' },
						{ id: 'avtr_bare', name: 'Bare', authorId: 'usr_other', imageUrl: 'https://img/bare' }
					]
				: []
		);
		const rows = await load(tabs('usr_other').state);
		expect(rows.map((row) => [row.id, row.image])).toEqual([
			['avtr_full', 'https://img/thumb'],
			['avtr_bare', 'https://img/bare']
		]);
	});
});

// The sort chosen for your own avatars changed after looking at someone else's pop-up.
describe('upstream #1817 your avatar sort', () => {
	test('looking at another user and coming back keeps the sort and the group you chose', async () => {
		get.mockImplementation(async (path: string) =>
			path === '/1/accounts/usr_me/avatars'
				? [
						{ avatar: { id: 'avtr_old', name: 'Anna', releaseStatus: 'public', updatedAt: '2026-01-01' } },
						{ avatar: { id: 'avtr_new', name: 'Zed', releaseStatus: 'private', updatedAt: '2026-05-01' } }
					]
				: []
		);
		const { shown, state } = tabs('usr_me');
		state.tabSort.avatars = 'name';
		state.avatarGroup = 'private';

		state.reset();
		shown.id = 'usr_other';
		await load(state);
		state.reset();
		shown.id = 'usr_me';
		const rows = await load(state);

		expect(state.avatarGroup).toBe('private');
		expect(state.sortRows('avatars', rows).map((row) => row.name)).toEqual(['Anna', 'Zed']);
	});
});

// A group joined while VRChat was closed is not in its saved order: moving it did nothing, and
// moving it down dropped the last saved group.
describe('upstream #1839 reordering groups when the saved order is incomplete', () => {
	test('the missing group is appended and moves, and no group is lost', async () => {
		registry.read.mockResolvedValue('["grp_c","grp_gone","grp_a"]');
		registry.set.mockResolvedValue(undefined);
		const { state } = tabs('usr_me');
		state.lists = { groups: { loading: false, rows: ['a', 'b', 'c'].map((id) => ({ id: `grp_${id}`, name: id, groupInfo: {} as never })) } };

		await state.enterGroupEdit();
		expect(state.inGameOrder).toEqual(['grp_c', 'grp_a', 'grp_b']);
		await state.moveGroup('grp_b', 'up');

		expect(state.inGameOrder).toEqual(['grp_c', 'grp_b', 'grp_a']);
		expect(JSON.parse(registry.set.mock.calls.at(-1)?.[1] as string)).toEqual(['grp_c', 'grp_b', 'grp_a']);
	});
});

// The original was about to take the Avatars tab off your own profile.
describe('upstream #1674 your own profile lists your avatars', () => {
	test('the Avatars tab reads your uploads', async () => {
		get.mockImplementation(async (path: string) => (path === '/1/accounts/usr_me/avatars' ? [{ avatar: { id: 'avtr_mine', name: 'Mine', releaseStatus: 'private' } }] : []));
		const rows = await load(tabs('usr_me').state);
		expect(rows.map((row) => row.name)).toEqual(['Mine']);
	});
});
