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
			get: vi.fn((path: string, query?: unknown) => answer('GET', path, query)),
			post: vi.fn((path: string, body?: unknown) => answer('POST', path, body)),
			put: vi.fn((path: string, body?: unknown) => answer('PUT', path, body)),
			patch: vi.fn((path: string, body?: unknown) => answer('PATCH', path, body)),
			delete: vi.fn((path: string) => answer('DELETE', path))
		}
	};
});
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), warning: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));
const userDialog = vi.hoisted(() => ({ setLabel: vi.fn(), setProfile: vi.fn(), profileOf: vi.fn((): unknown => undefined) }));
vi.mock('../people/user-dialog.svelte.js', () => ({ userDialog }));
const sidebar = vi.hoisted(() => ({ friends: [] as unknown[], failFriends: false, loadMe: vi.fn(async () => {}), me: { hasSharedConnectionsOptOut: false } as unknown }));
vi.mock('../people/sidebar-data.svelte.js', () => ({
	sidebarData: {
		get me() {
			return sidebar.me;
		},
		loadMe: sidebar.loadMe,
		ensureFriends: () => (sidebar.failFriends ? Promise.reject(new Error('friends failed')) : Promise.resolve(sidebar.friends))
	}
}));
const moderations = vi.hoisted(() => ({ list: [] as unknown[], fail: false, forget: vi.fn(), ages: [] as unknown[] }));
vi.mock('../people/player-moderations.js', () => ({
	playerModerations: async (age?: number) => {
		moderations.ages.push(age);
		if (moderations.fail) throw new Error('moderations failed');
		return moderations.list;
	},
	forgetPlayerModerations: moderations.forget
}));
const announced = vi.hoisted(() => vi.fn());
vi.mock('../people/custom-tags.svelte.js', () => ({ announceUserDialog: announced }));
const agent = vi.hoisted(() => ({ can: true, read: vi.fn(async (): Promise<Record<string, number> | null> => ({})), set: vi.fn(async () => {}) }));
vi.mock('../agent/desktop.svelte.js', () => ({ agentCan: () => agent.can }));
vi.mock('../agent/agent.js', () => ({ AVATAR_HIDE: 4, AVATAR_SHOW: 5, readLocalModerations: agent.read, setLocalModeration: agent.set }));
const avatar = vi.hoisted(() => ({ lookup: vi.fn(async () => ({ avatarId: 'avtr_1', ownerId: 'usr_x', avatarName: 'Avi' })), open: vi.fn(async (): Promise<string | undefined> => undefined) }));
vi.mock('../content/avatar-lookup.js', () => ({ lookupAvatar: avatar.lookup, openAvatarFromImage: avatar.open }));
vi.mock('../instances/instance-launch.svelte.js', () => ({ noteInstance: (instance: unknown) => instance }));
const invites = vi.hoisted(() => ({ requestInvite: vi.fn(async () => {}), sendBoop: vi.fn(async () => {}), sendInvite: vi.fn(async () => {}) }));
vi.mock('../people/invites-api.js', () => ({ requestInvite: invites.requestInvite, sendBoop: invites.sendBoop, sendInvite: invites.sendInvite }));
const friendsApi = vi.hoisted(() => ({ acceptFriendRequest: vi.fn(async () => {}), cancelFriendRequest: vi.fn(async () => {}), declineFriendRequest: vi.fn(async () => {}), sendFriendRequest: vi.fn(async () => {}), unfriend: vi.fn(async () => {}) }));
vi.mock('../people/friends-api.js', () => friendsApi);

const { UserDetails } = await import('../people/user-details.svelte.js');

// The user pop-up's module: the original's UserDialog (showUserDialog and its commands), loaded
// from the user and the parts around it, each with a status.
const own = '/1/accounts/usr_me';
const user = { id: 'usr_x', displayName: 'Xena', tags: [], state: 'online', location: 'wrld_1:123', iconUrl: 'https://img/icon', currentAvatarImageUrl: 'https://img/avatar', badges: [{ badgeId: 'bdg_1', badgeName: 'B', showcased: false }] };

function details(loaded: (id: string) => void = () => {}) {
	return new UserDetails(() => 'usr_me', loaded);
}

beforeEach(() => {
	calls.length = 0;
	server.fails.clear();
	server.delays = {};
	sidebar.friends = [{ userId: 'usr_x', friendNumber: 7, location: 'wrld_1:123' }];
	sidebar.failFriends = false;
	sidebar.me = { hasSharedConnectionsOptOut: false };
	moderations.list = [{ id: 'mod_1', type: 'mute', targetUserId: 'usr_x' }];
	moderations.fail = false;
	moderations.ages.length = 0;
	moderations.forget.mockClear();
	agent.can = true;
	agent.read.mockResolvedValue({ usr_x: 4 });
	agent.set.mockClear();
	avatar.lookup.mockClear();
	avatar.open.mockClear();
	invites.requestInvite.mockClear();
	invites.sendBoop.mockClear();
	invites.sendInvite.mockClear();
	for (const fn of Object.values(friendsApi)) fn.mockClear();
	toast.success.mockClear();
	toast.error.mockClear();
	toast.warning.mockClear();
	sidebar.loadMe.mockClear();
	userDialog.setLabel.mockClear();
	userDialog.setProfile.mockClear();
	userDialog.profileOf.mockReturnValue(undefined);
	announced.mockClear();
	server.routes = {
		'/1/users/usr_x': user,
		'/1/users/usr_x/history': { displayNames: [{ previousDisplayName: 'Old', changedAt: 'c' }] },
		[`${own}/users/usr_x/relationship`]: { isFriend: true, incomingRequest: false, outgoingRequest: false, note: 'a note' },
		'/1/users/usr_me': { id: 'usr_me', location: 'wrld_2:9' },
		'/1/users/usr_x/memo': { memo: 'a memo' },
		[`${own}/users/usr_x/public-profile`]: { themeId: 't' },
		[`${own}/users/usr_x/together`]: { joinCount: 3, timeTogetherMs: 10, friendLog: [] },
		[`${own}/users/usr_x/mutual-counts`]: { friends: 2, groups: 1 },
		'/1/instances/wrld_1%3A123': { location: 'wrld_1:123', worldName: 'World' },
		'/1/worlds/wrld_1': { thumbnailImageUrl: 'https://img/world' },
		'/1/instances/wrld_2%3A9': { location: 'wrld_2:9', worldName: 'Mine' },
		'/1/users/usr_x/memo/put': {},
		[`${own}/user-notes/usr_x`]: {},
		[`${own}/moderations/usr_x/block`]: {},
		[`${own}/badges/bdg_1`]: { hidden: false, showcased: true }
	};
});

async function opened(d = details()) {
	d.open('usr_x');
	await d.load('usr_x');
	return d;
}

describe('loading', () => {
	test('upstream #518 shows the user with previous names and every part loaded', async () => {
		const loaded = vi.fn();
		const d = details(loaded);
		await d.load('usr_x');

		expect(d.user?.displayName).toBe('Xena');
		expect(d.history?.displayNames).toEqual([{ previousDisplayName: 'Old', changedAt: 'c' }]);
		expect(d.friend?.friendNumber).toBe(7);
		expect(d.friendNumbers.get('usr_x')).toBe(7);
		expect(d.moderations.map((item) => item.type)).toEqual(['mute']);
		expect(d.relationship?.note).toBe('a note');
		expect(d.isFriend).toBe(true);
		expect(d.note).toBe('a note');
		expect(d.ownLocation).toBe('wrld_2:9');
		expect(d.canInvite).toBe(true);
		expect(d.memo).toBe('a memo');
		expect(d.together?.joinCount).toBe(3);
		expect(d.mutualCounts).toEqual({ friends: 2, groups: 1 });
		expect(d.instance?.location).toBe('wrld_1:123');
		expect(d.worldThumbnail).toBe('https://img/world');
		expect(d.iconAvatar?.lookup.avatarName).toBe('Avi');
		expect(d.parts).toEqual({ user: 'loaded', local: 'absent', history: 'loaded', friends: 'loaded', moderations: 'loaded', relationship: 'loaded', self: 'loaded', memo: 'loaded', profile: 'loaded', together: 'loaded', mutuals: 'loaded', instance: 'loaded', world: 'loaded', iconAvatar: 'loaded' });
		expect(userDialog.setLabel).toHaveBeenCalledWith('usr_x', 'Xena');
		expect(userDialog.setProfile).toHaveBeenCalledWith('usr_x', { themeId: 't' });
		expect(loaded).toHaveBeenCalledWith('usr_x');
	});

	test('a refresh asks VRChat, and the relationship waits for the user it stores first', async () => {
		let release!: () => void;
		server.delays['/1/users/usr_x'] = new Promise((resolve) => (release = resolve));
		const d = details();
		const loading = d.load('usr_x', true);
		await new Promise((resolve) => setTimeout(resolve, 5));
		expect(calls.some((c) => c.path.endsWith('/relationship'))).toBe(false);
		release();
		await loading;

		expect(calls[0]).toEqual({ method: 'GET', path: '/1/users/usr_x', body: { refresh: true, account: 'usr_me' } });
		expect(calls.some((c) => c.path.endsWith('/relationship'))).toBe(true);
		expect(moderations.ages).toEqual([0]);
	});

	test('an open reads what is stored and the moderations at their usual age', async () => {
		await opened();
		expect(calls.find((c) => c.path === '/1/users/usr_x')?.body).toEqual({ refresh: false, account: 'usr_me' });
		expect(moderations.ages.every((age) => age === undefined)).toBe(true);
	});

	test('a refused user read is the load error and the status', async () => {
		server.fails.add('/1/users/usr_x');
		const d = details();
		await d.load('usr_x');

		expect(d.user).toBeUndefined();
		expect(d.parts.user).toBe('failed');
		expect(d.loadError).toBe('/1/users/usr_x failed');
		expect(calls.some((c) => c.path.endsWith('/together'))).toBe(false);
	});

	test('a user the server has never seen says so', async () => {
		const { ApiError } = await import('../api/client.js');
		const { api } = await import('../api/client.js');
		vi.mocked(api.get).mockImplementationOnce(async () => {
			throw new ApiError(404, { type: 'User.NotFound', title: 't', status: 404 } as never, 'Not found');
		});
		const d = details();
		await d.load('usr_x');

		expect(d.loadError).toBe('The server has never seen this user. Refresh to fetch them from VRChat.');
	});

	test('a part that failed is failed, with its error, and the user still shows', async () => {
		for (const path of ['/1/users/usr_x/history', '/1/users/usr_x/memo', `${own}/users/usr_x/relationship`, '/1/users/usr_me', `${own}/users/usr_x/together`, `${own}/users/usr_x/mutual-counts`, `${own}/users/usr_x/public-profile`, '/1/instances/wrld_1%3A123', '/1/worlds/wrld_1'])
			server.fails.add(path);
		sidebar.failFriends = true;
		moderations.fail = true;
		avatar.lookup.mockRejectedValueOnce(new Error('lookup failed'));
		const d = details();
		await d.load('usr_x');

		expect(d.user?.displayName).toBe('Xena');
		for (const part of ['history', 'friends', 'moderations', 'relationship', 'self', 'memo', 'profile', 'together', 'mutuals', 'instance', 'world', 'iconAvatar'] as const) expect(d.parts[part], part).toBe('failed');
		expect(d.errors.history).toBe('/1/users/usr_x/history failed');
		expect(d.errors.friends).toBe('friends failed');
		expect(d.errors.moderations).toBe('moderations failed');
		expect(d.errors.iconAvatar).toBe('lookup failed');
		expect(d.memo).toBe('');
		expect(d.canInvite).toBe(false);
		expect(d.loadError).toBe('');
		// A profile that could not be read still counts as "no theme", as before.
		expect(userDialog.setProfile).toHaveBeenCalledWith('usr_x', {});
	});

	test('a part the server has nothing for (404) is absent, not failed', async () => {
		for (const path of ['/1/users/usr_x/history', '/1/users/usr_x/memo', `${own}/users/usr_x/relationship`, `${own}/users/usr_x/together`, `${own}/users/usr_x/mutual-counts`, `${own}/users/usr_x/public-profile`, '/1/instances/wrld_1%3A123', '/1/worlds/wrld_1'])
			delete server.routes[path];
		const d = details();
		await d.load('usr_x');

		expect(Object.values(d.parts).filter((status) => status === 'failed')).toEqual([]);
		expect(d.parts.relationship).toBe('absent');
		expect(d.parts.memo).toBe('absent');
		expect(d.isFriend).toBe(true);
	});

	test('your own pop-up loads play time without shared counts or an icon lookup', async () => {
		server.routes[`${own}/users/usr_me/together`] = { joinCount: 1, timeTogetherMs: 60000, friendLog: [] };
		server.routes['/1/users/usr_me'] = { id: 'usr_me', displayName: 'Me', tags: [], state: 'offline', iconUrl: 'https://img/icon' };
		const d = details();
		await d.load('usr_me');

		expect(d.isSelf).toBe(true);
		expect(calls.some((c) => c.path.endsWith('/mutual-counts'))).toBe(false);
		expect(avatar.lookup).not.toHaveBeenCalled();
		expect(d.parts.together).toBe('loaded');
		expect(d.together?.timeTogetherMs).toBe(60000);
	});

	test('an account that hides its shared connections asks for no counts', async () => {
		sidebar.me = { hasSharedConnectionsOptOut: true };
		const d = await opened();

		expect(calls.some((c) => c.path.endsWith('/mutual-counts'))).toBe(false);
		expect(d.parts.mutuals).toBe('absent');
	});

	test('someone who is not online has no instance to read', async () => {
		server.routes['/1/users/usr_x'] = { ...user, state: 'offline' };
		const d = await opened();

		expect(calls.some((c) => c.path.startsWith('/1/instances/wrld_1'))).toBe(false);
		expect(d.instance).toBeUndefined();
		expect(d.parts.instance).toBe('absent');
	});

	test('a slower answer for a user that is no longer open does not replace the new one', async () => {
		let release!: () => void;
		server.delays['/1/users/usr_x'] = new Promise((resolve) => (release = resolve));
		server.routes['/1/users/usr_y'] = { ...user, id: 'usr_y', displayName: 'Yan' };
		const d = details();
		d.open('usr_x');
		d.open('usr_y');
		await vi.waitFor(() => expect(d.user?.displayName).toBe('Yan'));
		release();
		await new Promise((resolve) => setTimeout(resolve, 10));

		expect(d.user?.displayName).toBe('Yan');
		expect(userDialog.setLabel).not.toHaveBeenCalledWith('usr_x', expect.anything());
	});

	test('open clears what the last user showed and tells the PC which user is shown', async () => {
		const d = await opened();
		server.delays['/1/users/usr_z'] = new Promise(() => {});
		d.open('usr_z');

		expect(d.user).toBeUndefined();
		expect(d.memo).toBe('');
		expect(d.relationship).toBeUndefined();
		expect(d.moderations).toEqual([]);
		expect(announced).toHaveBeenLastCalledWith('usr_me', 'usr_z');
	});

	test('the PC\'s hidden avatars are read through the agent, and a refusal is a failed part', async () => {
		const d = details();
		d.id = 'usr_x';
		await d.loadLocalAvatar('usr_x');
		expect(d.localAvatar).toBe(4);
		expect(d.avatarHidden).toBe(true);
		expect(d.parts.local).toBe('loaded');

		agent.read.mockRejectedValueOnce(new Error('agent failed'));
		await d.loadLocalAvatar('usr_x');
		expect(d.parts.local).toBe('failed');
		expect(d.errors.local).toBe('agent failed');

		agent.can = false;
		agent.read.mockClear();
		await details().loadLocalAvatar('usr_x');
		expect(agent.read).not.toHaveBeenCalled();
	});
});

describe('commands', () => {
	test('a moderation asks first, then POSTs it, forgets the cached list and reads the moderations again', async () => {
		const d = await opened();
		moderations.list = [{ id: 'mod_2', type: 'block', targetUserId: 'usr_x' }];
		calls.length = 0;
		d.moderate('block', 'Block', false);
		expect(calls).toEqual([]);
		expect(d.actions.confirming?.destructive).toBe(true);
		await d.actions.confirming?.run();

		expect(calls).toEqual([{ method: 'POST', path: `${own}/moderations/usr_x/block`, body: undefined }]);
		expect(moderations.forget).toHaveBeenCalled();
		expect(d.hasModeration('block')).toBe(true);
		expect(toast.success).toHaveBeenCalledWith('User moderated');
	});

	test('turning a moderation off DELETEs it', async () => {
		server.routes[`${own}/moderations/usr_x/mute`] = {};
		const d = await opened();
		moderations.list = [];
		calls.length = 0;
		d.moderate('mute', 'Unmute', true);
		await d.actions.confirming?.run();

		expect(calls[0]).toEqual({ method: 'DELETE', path: `${own}/moderations/usr_x/mute`, body: undefined });
		expect(d.hasModeration('mute')).toBe(false);
	});

	test('hiding an avatar toggles through the agent, and pressing it again clears it', async () => {
		const d = details();
		d.id = 'usr_x';
		await d.setLocalAvatar(4);
		expect(agent.set).toHaveBeenLastCalledWith('usr_x', 4);
		expect(d.localAvatar).toBe(4);
		await d.setLocalAvatar(4);
		expect(agent.set).toHaveBeenLastCalledWith('usr_x', 0);
		expect(d.localAvatar).toBe(0);

		agent.set.mockRejectedValueOnce(new Error('no'));
		await d.setLocalAvatar(5);
		expect(toast.error).toHaveBeenCalledWith('Failed to change avatar moderation');
		expect(d.localAvatar).toBe(0);
	});

	test('upstream #392 saving the note and memo PUTs what changed and keeps the saved note through the bio symbols', async () => {
		const d = await opened();
		d.editNoteAndMemo();
		expect([d.draftNote, d.draftMemo, d.editingMemo]).toEqual(['a note', 'a memo', true]);
		d.draftMemo = 'new memo';
		d.draftNote = 'new note';
		calls.length = 0;
		await d.saveNoteAndMemo();

		expect(calls).toEqual([
			{ method: 'PUT', path: '/1/users/usr_x/memo', body: { memo: 'new memo' } },
			{ method: 'PUT', path: `${own}/user-notes/usr_x`, body: { note: 'new note' } }
		]);
		expect(d.memo).toBe('new memo');
		expect(d.note).toBe('new note');
		expect(d.editingMemo).toBe(false);
		expect(d.saving).toBe('');
	});

	test('an empty memo deletes it, and an unchanged field is not sent', async () => {
		server.routes['/1/users/usr_x/memo'] = { memo: 'a memo' };
		const d = await opened();
		d.editNoteAndMemo();
		d.draftMemo = '  ';
		calls.length = 0;
		await d.saveNoteAndMemo();

		expect(calls.map((c) => c.method)).toEqual(['DELETE']);
	});

	test('a refused save keeps the editor open and says why', async () => {
		const d = await opened();
		d.editNoteAndMemo();
		d.draftMemo = 'x';
		server.fails.add('/1/users/usr_x/memo');
		await d.saveNoteAndMemo();

		expect(d.editingMemo).toBe(true);
		expect(d.actions.error).toBe('/1/users/usr_x/memo failed');
		expect(d.memo).toBe('a memo');
		expect(d.saving).toBe('');
	});

	test('showing a badge hides it from nowhere else: hiding takes it out of the showcase', async () => {
		const d = await opened();
		await d.updateBadge(d.user!.badges![0]!, { showcased: true });

		expect(calls.at(-1)).toEqual({ method: 'PUT', path: `${own}/badges/bdg_1`, body: { hidden: false, showcased: true } });
		expect(d.user?.badges?.[0]?.showcased).toBe(true);
		expect(toast.success).toHaveBeenCalledWith('Badge updated');

		await d.updateBadge(d.user!.badges![0]!, { hidden: true });
		expect(calls.at(-1)?.body).toEqual({ hidden: true, showcased: false });
	});

	test('a refused badge change is a toast', async () => {
		const d = await opened();
		server.fails.add(`${own}/badges/bdg_1`);
		await d.updateBadge(d.user!.badges![0]!, { hidden: true });

		expect(toast.error).toHaveBeenCalledWith(`${own}/badges/bdg_1 failed`);
	});

	test('a friend request is asked first, sent, and the user loads again from VRChat', async () => {
		const d = await opened();
		calls.length = 0;
		d.confirmFriendAction('Send Friend Request', 'send');
		expect(friendsApi.sendFriendRequest).not.toHaveBeenCalled();
		await d.actions.confirming?.run();

		expect(friendsApi.sendFriendRequest).toHaveBeenCalledWith('usr_x');
		expect(calls[0]).toMatchObject({ method: 'GET', path: '/1/users/usr_x', body: { refresh: true } });
	});

	test('accept, decline and cancel call their own endpoint', async () => {
		const d = await opened();
		for (const [action, fn] of [
			['accept', friendsApi.acceptFriendRequest],
			['decline', friendsApi.declineFriendRequest],
			['cancel', friendsApi.cancelFriendRequest]
		] as const) {
			d.confirmFriendAction(action, action);
			await d.actions.confirming?.run();
			expect(fn).toHaveBeenCalledWith('usr_x');
		}
	});

	test('unfriending asks first, is destructive and says so', async () => {
		const d = await opened();
		d.confirmUnfriend();
		expect(d.actions.confirming?.destructive).toBe(true);
		await d.actions.confirming?.run();

		expect(friendsApi.unfriend).toHaveBeenCalledWith('usr_x');
		expect(toast.success).toHaveBeenCalledWith('Unfriended');
	});

	test('a refused friend action is the actions error', async () => {
		const d = await opened();
		friendsApi.sendFriendRequest.mockRejectedValueOnce(new Error('too many'));
		d.confirmFriendAction('Send', 'send');
		await d.actions.confirming?.run();

		expect(d.actions.error).toBe('too many');
	});

	test('inviting sends your location with its world name, and a world VRChat will not describe still gets the invite', async () => {
		const d = await opened();
		d.invite();
		await vi.waitFor(() => expect(invites.sendInvite).toHaveBeenCalledWith('usr_x', 'wrld_2:9', 'Mine', { messageSlot: undefined, photo: undefined }));
		expect(toast.success).toHaveBeenCalledWith('Invite sent');

		delete server.routes['/1/instances/wrld_2%3A9'];
		await d.sendInvite(2, null);
		expect(invites.sendInvite).toHaveBeenLastCalledWith('usr_x', 'wrld_2:9', '', { messageSlot: 2, photo: null });
	});

	test('request invite and boop say their own messages', async () => {
		const d = await opened();
		d.requestInviteNow();
		await vi.waitFor(() => expect(toast.success).toHaveBeenCalledWith('Request invite sent'));
		d.boop('emj_1');
		await vi.waitFor(() => expect(invites.sendBoop).toHaveBeenCalledWith('usr_x', 'emj_1'));
		expect(toast.success).toHaveBeenCalledWith('Boop sent');
		await d.sendRequestInvite(1, null);
		expect(invites.requestInvite).toHaveBeenLastCalledWith('usr_x', { requestSlot: 1, photo: null });
	});

	test('showing the avatar author warns with what the lookup says, and a refusal is a toast', async () => {
		const d = await opened();
		avatar.open.mockResolvedValueOnce('This avatar is private');
		await d.showAvatarAuthor();
		expect(avatar.open).toHaveBeenCalledWith('https://img/avatar', 'usr_x');
		expect(toast.warning).toHaveBeenCalledWith('This avatar is private');

		avatar.open.mockRejectedValueOnce(new Error('lookup refused'));
		await d.showAvatarAuthor();
		expect(toast.error).toHaveBeenCalledWith('lookup refused');
	});
});

// The original's resetHome (UserDialogInfoTab): clears your home world after a confirm.
describe('reset home', () => {
	test('asks first, then DELETEs the account home, reloads the account and says so', async () => {
		server.routes[`${own}/home`] = {};
		const d = await opened();
		calls.length = 0;
		d.resetHome();
		expect(calls).toEqual([]);
		expect(d.actions.confirming?.command).toBe('Reset Home');
		await d.actions.confirming?.run();

		expect(calls).toEqual([{ method: 'DELETE', path: `${own}/home`, body: undefined }]);
		expect(sidebar.loadMe).toHaveBeenCalled();
		expect(toast.success).toHaveBeenCalledWith('Home world has been reset');
	});

	test('a refused reset shows the error and does not reload the account', async () => {
		server.routes[`${own}/home`] = {};
		server.fails.add(`${own}/home`);
		const d = await opened();
		d.resetHome();
		await d.actions.confirming?.run();

		expect(sidebar.loadMe).not.toHaveBeenCalled();
		expect(d.actions.error).toBe(`${own}/home failed`);
	});
});
