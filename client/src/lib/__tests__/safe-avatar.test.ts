import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { AccountSettings } from '../api/types.js';

const ID = 'avtr_11111111-2222-3333-4444-abcdefabcdef';
const OTHER = 'avtr_99999999-2222-3333-4444-abcdefabcdef';
const PATH = '/1/accounts/usr_me/settings';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }));
vi.mock('../api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api }));
const auth = vi.hoisted(() => ({ ownerUserId: 'usr_me' }));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ vrchatAuth: auth }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const { accountSettings } = await import('../settings/account-settings.svelte.js');
const { parseAvatarId, safeAvatar } = await import('../avatars/safe-avatar.svelte.js');
const { m } = await import('../paraglide/messages.js');

let server: AccountSettings;

beforeEach(() => {
	vi.resetAllMocks();
	auth.ownerUserId = 'usr_me';
	accountSettings.reset('');
	server = { youtubeApiKey: 'key', vrcQuitFix: true, safeAvatarId: null } as AccountSettings;
	api.get.mockImplementation(async () => ({ ...server }));
	// As the server does: everything is replaced, but a safe avatar left out is kept.
	api.put.mockImplementation(async (_path: string, body: AccountSettings) => (server = { safeAvatarId: server.safeAvatarId, ...body }));
});

test('only a whole avatar id is taken, trimmed and in lower case', () => {
	expect(parseAvatarId(`  ${ID}\n`)).toBe(ID);
	expect(parseAvatarId(`avtr_${ID.slice(5).toUpperCase()}`)).toBe(ID);
	for (const bad of ['', 'avtr_', 'avtr_1', ID.slice(5), ID.slice(0, -1), `${ID}0`, `${ID} ${OTHER}`, ID.replace('avtr_', 'wrld_'), `https://vrchat.com/home/avatar/${ID}`])
		expect(parseAvatarId(bad), bad).toBeNull();
});

describe('changing the safe avatar', () => {
	test('opening the badge reports failed reads and preserves an active form', async () => {
		api.get.mockRejectedValueOnce(new Error('badge unavailable'));
		await safeAvatar.loadBadge();
		expect(toast.error).toHaveBeenLastCalledWith('badge unavailable');
		await safeAvatar.loadBadge();
		const form = accountSettings.settings;
		accountSettings.youtubeKeyDraft = 'unfinished';
		await safeAvatar.loadBadge();
		expect(accountSettings.settings).toBe(form);
		expect(accountSettings.youtubeKeyDraft).toBe('unfinished');
		expect(api.get).toHaveBeenCalledTimes(2);
	});

	test('sets, replaces and clears it through the account settings and nothing else', async () => {
		expect(await safeAvatar.change(ID)).toBe(true);
		expect(accountSettings.settings?.safeAvatarId).toBe(ID);
		expect(toast.success).toHaveBeenLastCalledWith(m.safe_avatar_saved(), { description: m.safe_avatar_description() });
		expect(await safeAvatar.change(OTHER)).toBe(true);
		expect(await safeAvatar.change(null)).toBe(true);
		expect(toast.success).toHaveBeenLastCalledWith(m.safe_avatar_cleared());

		expect(api.put.mock.calls.map(([path, body]) => [path, body.safeAvatarId])).toEqual([[PATH, ID], [PATH, OTHER], [PATH, null]]);
		expect(new Set(api.get.mock.calls.map(([path]) => path))).toEqual(new Set([PATH]));
		expect(api.post).not.toHaveBeenCalled();
	});

	test('keeps what another browser changed since the settings were read', async () => {
		await accountSettings.refresh();
		server = { ...server, vrcQuitFix: false };
		await safeAvatar.change(ID);
		expect(api.put).toHaveBeenCalledExactlyOnceWith(PATH, { ...server, vrcQuitFix: false, safeAvatarId: ID });
	});

	test('an id that is not whole is refused without a request', async () => {
		expect(await safeAvatar.change('avtr_1')).toBe(false);
		expect(toast.error).toHaveBeenCalledWith(m.safe_avatar_id_invalid());
		expect(api.get).not.toHaveBeenCalled();
		expect(api.put).not.toHaveBeenCalled();
	});

	test('a failed read saves nothing, a failed save keeps the old one, and both say why', async () => {
		server.safeAvatarId = OTHER;
		api.get.mockRejectedValueOnce(new Error('no read'));
		expect(await safeAvatar.change(ID)).toBe(false);
		expect(api.put).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenLastCalledWith('no read');

		api.put.mockRejectedValueOnce(new Error('no save'));
		expect(await safeAvatar.change(ID)).toBe(false);
		expect(toast.error).toHaveBeenLastCalledWith('no save');
		expect(accountSettings.settings?.safeAvatarId).toBe(OTHER);
		expect(toast.success).not.toHaveBeenCalled();
		expect(safeAvatar.busy).toBe(false);
	});

	test('a change cut short by another read of the settings says so, and not with an older error', async () => {
		api.put.mockRejectedValueOnce(new Error('older'));
		await safeAvatar.change(OTHER);
		toast.error.mockClear();
		const read = Promise.withResolvers<AccountSettings>();
		api.get.mockClear();
		api.get.mockReturnValueOnce(read.promise);
		const change = safeAvatar.change(ID);
		await vi.waitFor(() => expect(api.get).toHaveBeenCalled());
		await accountSettings.load();
		read.resolve(server);
		expect(await change).toBe(false);
		expect(api.put).toHaveBeenCalledTimes(1);
		expect(toast.error).toHaveBeenCalledExactlyOnceWith(m.safe_avatar_failed());
	});

	test('a choice does not follow a switch to another account', async () => {
		const read = Promise.withResolvers<AccountSettings>();
		api.get.mockReturnValueOnce(read.promise);
		const change = safeAvatar.change(ID);
		await vi.waitFor(() => expect(api.get).toHaveBeenCalled());
		auth.ownerUserId = 'usr_b';
		accountSettings.reset('usr_b');
		read.resolve(server);
		expect(await change).toBe(false);
		expect(api.put).not.toHaveBeenCalled();
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).not.toHaveBeenCalled();
	});
});

describe('saving another setting', () => {
	test.each([['replaced', OTHER], ['cleared', null]])('leaves a safe avatar another browser %s alone, and shows it', async (_what, now) => {
		server.safeAvatarId = ID;
		await accountSettings.refresh();
		server = { ...server, safeAvatarId: now };
		expect(await accountSettings.save({ vrcQuitFix: false })).toBe(true);
		expect(api.put.mock.calls[0][1]).not.toHaveProperty('safeAvatarId');
		expect(server).toMatchObject({ vrcQuitFix: false, safeAvatarId: now });
		expect(accountSettings.settings?.safeAvatarId).toBe(now);
	});

	test.each([['set', null, ID], ['cleared', OTHER, null]])('queued around it keeps a safe avatar being %s', async (_what, before, after) => {
		server.safeAvatarId = before;
		await accountSettings.refresh();
		const saves = [accountSettings.save({ vrcQuitFix: false }), accountSettings.save({ safeAvatarId: after }), accountSettings.save({ youtubeApiKey: 'new' })];
		expect(accountSettings.settings?.safeAvatarId).toBe(after);
		expect(await Promise.all(saves)).toEqual([true, true, true]);
		expect(api.put.mock.calls.map(([, body]) => 'safeAvatarId' in body)).toEqual([false, true, false]);
		expect(server).toEqual({ youtubeApiKey: 'new', vrcQuitFix: false, safeAvatarId: after });
		expect(accountSettings.settings).toEqual(server);
	});

	test('after a failed change of the safe avatar does not send that choice', async () => {
		server.safeAvatarId = OTHER;
		await accountSettings.refresh();
		api.put.mockRejectedValueOnce(new Error('offline'));
		const saves = [accountSettings.save({ safeAvatarId: ID }), accountSettings.save({ vrcQuitFix: false })];
		expect(await Promise.all(saves)).toEqual([false, true]);
		expect(server).toMatchObject({ vrcQuitFix: false, safeAvatarId: OTHER });
		expect(accountSettings.settings?.safeAvatarId).toBe(OTHER);
	});
});

describe('refreshing the settings under an open page', () => {
	test('keeps them shown, and the key being typed', async () => {
		await accountSettings.refresh();
		accountSettings.youtubeKeyDraft = 'half typed';
		const read = Promise.withResolvers<AccountSettings>();
		api.get.mockReturnValueOnce(read.promise);
		const refresh = accountSettings.refresh();
		expect(accountSettings.settings).toEqual(server);
		read.resolve({ ...server, safeAvatarId: ID });
		await refresh;
		expect(accountSettings.settings?.safeAvatarId).toBe(ID);
		expect(accountSettings.youtubeKeyDraft).toBe('half typed');
	});

	test('an answer older than a change made meanwhile is dropped', async () => {
		await accountSettings.refresh();
		const read = Promise.withResolvers<AccountSettings>();
		const old = { ...server };
		api.get.mockReturnValueOnce(read.promise);
		const refresh = accountSettings.refresh();
		await vi.waitFor(() => expect(api.get).toHaveBeenCalledTimes(2));
		await accountSettings.save({ vrcQuitFix: false });
		read.resolve(old);
		expect(await refresh).toBe(true);
		expect(accountSettings.settings?.vrcQuitFix).toBe(false);
	});
});
