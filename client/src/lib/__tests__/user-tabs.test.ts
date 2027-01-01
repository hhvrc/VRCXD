import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { Friend } from '../api/types.js';

const providers = vi.hoisted(() => vi.fn((): string[] => []));
vi.mock('#lib/content/avatar-providers.js', () => ({ avatarProviders: providers }));
const get = vi.hoisted(() => vi.fn());
const send = vi.hoisted(() => ({ put: vi.fn(), post: vi.fn(), delete: vi.fn() }));
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('#lib/api/client.js')>()), api: { get, ...send } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
const sidebarData = vi.hoisted(() => ({ friends: [] as Friend[] }));
vi.mock('#lib/people/sidebar-data.svelte.js', () => ({ sidebarData }));

const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const registry = vi.hoisted(() => ({ read: vi.fn(), set: vi.fn() }));
vi.mock('#lib/agent/desktop.svelte.js', async (original) => ({ ...(await original<typeof import('#lib/agent/desktop.svelte.js')>()), agentCan: () => true }));
vi.mock('#lib/agent/agent.js', async (original) => ({ ...(await original<typeof import('#lib/agent/agent.js')>()), readRegistryKey: registry.read, setRegistryKey: registry.set }));

const { UserTabs } = await import('../components/details/user/user-tabs.svelte.js');
const { translation } = await import('#lib/settings/translation.svelte.js');
const { shiftKey } = await import('#lib/settings/table-settings.svelte.js');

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
	providers.mockReset();
	toast.error.mockReset();
});

test('Favorite Worlds searches all lists without a new request and restores the selected list', async () => {
	const { state, shown } = tabs('usr_other');
	get.mockResolvedValue([{ name: 'First', worlds: [{ name: 'Alpha' }] }, { name: 'Second', worlds: [{ name: 'Beta' }] }]);
	state.loadFavorites();
	await vi.waitFor(() => expect(state.favorites?.loading).toBe(false));
	state.favoriteList = '1';
	state.tabFilter = ' aLp ';
	expect(state.favoriteWorlds.map((w) => w.name)).toEqual(['Alpha']);
	state.tabFilter = ' ';
	expect(state.favoriteWorlds.map((w) => w.name)).toEqual(['Beta']);
	expect(get).toHaveBeenCalledTimes(1);
	state.tabFilter = 'Alpha';
	shown.id = 'usr_next';
	state.reset();
	expect(state.tabFilter).toBe('');
	expect(state.favoriteWorlds).toEqual([]);
});

test('Worlds initially sorts by most recent update and lets the user reverse the order', async () => {
	const { state } = tabs('usr_other');
	get.mockResolvedValue([{ id: 'wrld_z', name: 'Zebra', updated_at: '2026-01-01' }, { id: 'wrld_a', name: 'Alpha', updated_at: '2026-03-01' }]);
	state.loadTab('worlds');
	await vi.waitFor(() => expect(state.lists.worlds.loading).toBe(false));
	const names = () => state.sortRows('worlds', state.lists.worlds.rows).map((w) => w.name);
	expect(names()).toEqual(['Alpha', 'Zebra']);
	state.worldOrder = 'ascending';
	expect(names()).toEqual(['Zebra', 'Alpha']);
	expect(get).toHaveBeenCalledTimes(1);
});

test('Mutual Friends sorts by live activity, breaks online ties by login and keeps hidden rows last', async () => {
	const hidden = 'usr_00000000-0000-0000-0000-000000000000';
	const friend = (userId: string, fields: Partial<Friend>): Friend => ({
		userId, displayName: userId, state: 'offline', status: 'offline', friendNumber: 0, friendsSince: '', trustLevel: '', ...fields
	});
	sidebarData.friends = [
		friend('usr_a', { lastActivity: '2026-01-01' }),
		friend('usr_b', { lastActivity: '2026-01-02' }),
		friend('usr_c', { state: 'online', onlineFor: '2026-01-04', lastActivity: '2026-01-05', lastLogin: '2026-01-03' }),
		friend('usr_d', { state: 'online', onlineFor: '2026-01-04', lastActivity: '2026-01-04', lastLogin: '2026-01-04' })
	];
	get.mockResolvedValue([hidden, 'usr_a', 'usr_missing', 'usr_b', 'usr_c', 'usr_d', hidden].map((id) => ({ id, displayName: id })));
	const { state } = tabs('usr_other');
	state.loadTab('mutuals');
	await vi.waitFor(() => expect(state.lists.mutuals.loading).toBe(false));
	state.tabSort.mutuals = 'lastActive';
	const sorted = () => state.sortRows('mutuals', state.lists.mutuals.rows);
	expect(sorted().map((row) => row.id)).toEqual(['usr_d', 'usr_c', 'usr_b', 'usr_a', hidden, hidden, 'usr_missing']);
	expect(sorted().filter((row) => row.id === hidden).every((row) => !row.href)).toBe(true);
	sidebarData.friends = sidebarData.friends.map((f) => f.userId === 'usr_c' ? { ...f, onlineFor: '2026-01-05' } : f);
	expect(sorted()[0].id).toBe('usr_c');
	expect(get).toHaveBeenCalledExactlyOnceWith('/1/accounts/usr_me/users/usr_other/mutuals');
});

test('without automatic lookup the Avatars tab only reads stored avatars', async () => {
	get.mockResolvedValue([{ id: 'avtr_local', name: 'Local' }]);
	const rows = await load(tabs('usr_other').state);
	expect(rows.map((row) => row.id)).toEqual(['avtr_local']);
	expect(get).toHaveBeenCalledTimes(1);
	expect(get.mock.calls[0][0]).toBe('/1/accounts/usr_me/users/usr_other/avatars');
});

// Another user's Created Avatars showed names with empty pictures for the avatars a remote avatar
// database knows of, when it sends a picture but no thumbnail.
describe('upstream #1870 remote avatar database pictures', () => {
	test('an avatar with only an imageUrl shows that picture, and a thumbnail wins where there is one', async () => {
		providers.mockReturnValue(['one']);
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

// Public avatar lists used to have only an alphabetical sort.
test('upstream #39 public avatars sort by latest update across stored and remote results', async () => {
	providers.mockReturnValue(['one']);
	get.mockImplementation(async (path: string) => {
		if (path.endsWith('/search/avatars')) return [{ id: 'avtr_remote', name: 'Zulu', authorId: 'usr_other', updated_at: '2026-03-01' }];
		return [{ id: 'avtr_stored', name: 'Alpha', releaseStatus: 'public', updatedAt: '2026-02-01' }];
	});
	const { state } = tabs('usr_other');
	const rows = await load(state);
	state.tabSort.avatars = 'updated';
	expect(state.sortRows('avatars', rows).map((row) => row.name)).toEqual(['Zulu', 'Alpha']);
});

// The sort chosen for your own avatars changed after looking at someone else's pop-up.
describe('upstream #1817 your avatar sort', () => {
	// Authors need separate public and private groups even after reopening the tab.
	test('upstream #135 looking at another user and coming back keeps the sort and the group you chose', async () => {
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
		expect(rows.map((r) => [r.name, r.group])).toEqual([['Anna', 'public'], ['Zed', 'private']]);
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

// A bio in another language could not be read without copying it into a translator.
describe('upstream #1390 #1432 translating a bio', () => {
	afterEach(() => vi.unstubAllGlobals());

	test('shows it in the language picked, and the original again on a second press', async () => {
		const fetchMock = vi.fn(async (_url: string, _init: RequestInit) => ({ status: 200, json: async () => ({ data: { translations: [{ translatedText: 'こんにちは' }] } }) }) as Response);
		vi.stubGlobal('fetch', fetchMock);
		translation.enabled.value = true;
		translation.saveConfig({ type: 'google', key: 'k', endpoint: '', model: '', prompt: '' });
		translation.bioLanguage.value = 'ja';
		const { state } = tabs('usr_other');

		await state.translateBio('Hello');
		expect(state.translated).toEqual({ userId: 'usr_other', text: 'こんにちは' });
		expect(JSON.parse(fetchMock.mock.calls[0][1].body as string)).toMatchObject({ q: 'Hello\n\nTranslated by Google', target: 'ja' });

		await state.translateBio('Hello');
		expect(state.translated.text).toBe('');
		expect(fetchMock).toHaveBeenCalledTimes(1);
	});
});

/** Your own groups tab in edit mode, three groups, with the confirmations it asks for. */
async function groupEdit() {
	for (const request of Object.values(send)) request.mockReset().mockResolvedValue({});
	registry.read.mockResolvedValue('[]');
	const actions: { confirming?: { run: () => Promise<unknown> | void } } = {};
	const state = new UserTabs({ userId: () => 'usr_me', activeTab: () => 'groups', friendNumbers: () => new Map(), actions: actions as never });
	state.lists = { groups: { loading: false, rows: ['a', 'b', 'c'].map((id) => ({ id: `grp_${id}`, name: id, groupInfo: { memberCount: 5 } as never })) } };
	await state.enterGroupEdit();
	return { state, actions };
}
const paths = (request: typeof send.post) => request.mock.calls.map(([path]) => path);
const listed = (state: InstanceType<typeof UserTabs>) => state.lists.groups.rows.map((row) => row.id);

// Changing the visibility of many groups, or leaving them, was one group at a time.
describe('upstream #1244 managing several of your groups at once', () => {
	test('Select All ticks every group and a second press unticks them', async () => {
		const { state } = await groupEdit();
		state.selectAllGroups();
		expect([...state.groupSelected].sort()).toEqual(['grp_a', 'grp_b', 'grp_c']);
		state.selectAllGroups();
		expect(state.groupSelected).toEqual([]);
	});

	test('a visibility picked is set on each selected group', async () => {
		const { state } = await groupEdit();
		state.groupSelected = ['grp_a', 'grp_c'];
		await state.bulkGroupAction('visibility:friends');
		expect(send.put.mock.calls).toEqual([
			['/1/accounts/usr_me/groups/grp_a/members/usr_me', { visibility: 'friends' }],
			['/1/accounts/usr_me/groups/grp_c/members/usr_me', { visibility: 'friends' }]
		]);
	});

	test('Leave asks once, then leaves each selected group and keeps the rest', async () => {
		const { state, actions } = await groupEdit();
		state.groupSelected = ['grp_a', 'grp_c'];
		await state.bulkGroupAction('leave');
		expect(send.post).not.toHaveBeenCalled();
		await actions.confirming!.run();
		expect(paths(send.post)).toEqual(['/1/accounts/usr_me/groups/grp_a/leave', '/1/accounts/usr_me/groups/grp_c/leave']);
		expect(listed(state)).toEqual(['grp_b']);
	});
});

// Holding Shift turned the button red but the confirmation still came up.
describe('upstream #1268 Shift skips the confirmation when leaving groups', () => {
	afterEach(() => {
		shiftKey.held = false;
	});

	test('one group is left at once with Shift held, and asked about without it', async () => {
		const { state, actions } = await groupEdit();
		state.leaveGroupPrompt('grp_a');
		expect(actions.confirming).toBeDefined();
		expect(send.post).not.toHaveBeenCalled();

		actions.confirming = undefined;
		shiftKey.held = true;
		state.leaveGroupPrompt('grp_b');
		await vi.waitFor(() => expect(paths(send.post)).toEqual(['/1/accounts/usr_me/groups/grp_b/leave']));
		expect(actions.confirming).toBeUndefined();
	});

	test('so are the selected ones', async () => {
		const { state, actions } = await groupEdit();
		shiftKey.held = true;
		state.groupSelected = ['grp_a', 'grp_b'];
		await state.bulkGroupAction('leave');
		await vi.waitFor(() => expect(listed(state)).toEqual(['grp_c']));
		expect(actions.confirming).toBeUndefined();
	});
});

// The original's moveGroup* and Reset Order tell you when VRChat's registry would not take the order.
describe('saving the in-game group order', () => {
	test('a registry the agent cannot write shows a toast and keeps the order shown', async () => {
		registry.set.mockRejectedValue(new Error('no agent'));
		const { state } = tabs('usr_me');
		state.inGameOrder = ['grp_a', 'grp_b'];
		await state.moveGroup('grp_b', 'up');
		expect(toast.error).toHaveBeenCalledWith('Failed to save in-game group order');
		expect(state.inGameOrder).toEqual(['grp_b', 'grp_a']);
	});
});
