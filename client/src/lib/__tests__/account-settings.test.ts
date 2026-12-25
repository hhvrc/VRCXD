import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { AccountSettings } from '../api/types.js';

type Call = { request: string; body?: unknown };
const calls = vi.hoisted(() => [] as Call[]);
const server = vi.hoisted(() => ({
	settings: {} as Record<string, unknown>,
	putFails: false,
	keyValid: true,
	testFails: false
}));
vi.mock('../api/client.js', async (original) => {
	const actual = await original<typeof import('../api/client.js')>();
	return {
		...actual,
		api: {
			get: vi.fn(async (path: string) => {
				calls.push({ request: `GET ${path}` });
				if (path.endsWith('/settings')) return { ...server.settings };
				if (path.endsWith('/favorites')) return { groups: [{ type: 'friend', name: 'group_0', displayName: 'Close' }, { type: 'world', name: 'worlds1', displayName: 'Worlds' }] };
				return [{ name: 'Local' }];
			}),
			put: vi.fn(async (path: string, body: Record<string, unknown>) => {
				calls.push({ request: `PUT ${path}`, body });
				if (server.putFails) throw new Error('The server could not save');
				server.settings = { ...body };
				return { ...body };
			}),
			post: vi.fn(async (path: string, body: unknown) => {
				calls.push({ request: `POST ${path}`, body });
				if (server.testFails) throw new Error('YouTube did not answer');
				return { valid: server.keyValid };
			})
		}
	};
});
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/usr_me${rest}`, vrchatAuth: { ownerUserId: 'usr_me' } }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const { accountSettings } = await import('../settings/account-settings.svelte.js');

const initial = { screenshotHelper: false, youtubeApi: true, youtubeApiKey: 'old-key' } as unknown as AccountSettings;

beforeEach(async () => {
	calls.length = 0;
	server.settings = { ...initial };
	server.putFails = false;
	server.keyValid = true;
	server.testFails = false;
	toast.success.mockClear();
	toast.error.mockClear();
	await accountSettings.load();
	calls.length = 0;
});

describe('account settings', () => {
	test('load reads the settings, the key to edit and the friend groups to pick from', async () => {
		expect(accountSettings.settings).toEqual(initial);
		expect(accountSettings.youtubeKeyDraft).toBe('old-key');
		await vi.waitFor(() => expect(accountSettings.friendGroupOptions).toEqual([
			{ value: 'friend:group_0', label: 'Close' },
			{ value: 'local:Local', label: 'Local' }
		]));
	});

	test('a change shows at once and is saved whole', async () => {
		const saving = accountSettings.save({ screenshotHelper: true });
		expect(accountSettings.settings?.screenshotHelper).toBe(true);
		await saving;

		expect(calls).toEqual([{ request: 'PUT /1/accounts/usr_me/settings', body: { ...initial, screenshotHelper: true } }]);
		expect(accountSettings.error).toBe('');
	});

	// The registry backup dialog, the auto status dialog and the player list used to PUT their own
	// copy; every caller now saves through this one, so a later change carries an earlier one.
	test('a change saved by one caller is kept by the next, from whichever view it comes', async () => {
		await accountSettings.save({ vrcRegistryAutoBackup: false } as Partial<AccountSettings>);
		await accountSettings.save({ screenshotHelper: true });

		expect(calls[1]).toEqual({ request: 'PUT /1/accounts/usr_me/settings', body: { ...initial, vrcRegistryAutoBackup: false, screenshotHelper: true } });
	});

	test('a failed save says why', async () => {
		server.putFails = true;
		await accountSettings.save({ screenshotHelper: true });

		expect(accountSettings.error).toBe('The server could not save');
	});
});

// Upstream PR 1450: the YouTube API key is tested before it is kept.
describe('the YouTube API key', () => {
	test('a blank key is removed without asking YouTube', async () => {
		accountSettings.youtubeKeyDraft = '  ';
		await accountSettings.testYouTubeKey();

		expect(calls).toEqual([{ request: 'PUT /1/accounts/usr_me/settings', body: { ...initial, youtubeApiKey: '' } }]);
		expect(toast.success).toHaveBeenCalledWith('YouTube API key removed');
	});

	test('a key YouTube accepts is saved', async () => {
		accountSettings.youtubeKeyDraft = ' new-key ';
		await accountSettings.testYouTubeKey();

		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/settings/youtube-key-test', body: { apiKey: 'new-key' } },
			{ request: 'PUT /1/accounts/usr_me/settings', body: { ...initial, youtubeApiKey: 'new-key' } }
		]);
		expect(toast.success).toHaveBeenCalledWith('YouTube API key valid!');
		expect(accountSettings.testingYoutubeKey).toBe(false);
	});

	test('a key YouTube refuses is not saved, and the saved one is shown again', async () => {
		server.keyValid = false;
		accountSettings.youtubeKeyDraft = 'bad-key';
		await accountSettings.testYouTubeKey();

		expect(calls.map((c) => c.request)).toEqual(['POST /1/accounts/usr_me/settings/youtube-key-test']);
		expect(accountSettings.youtubeKeyDraft).toBe('old-key');
		expect(toast.error).toHaveBeenCalledWith('Invalid YouTube API key');
	});

	test('a test that fails says why and saves nothing', async () => {
		server.testFails = true;
		accountSettings.youtubeKeyDraft = 'new-key';
		await accountSettings.testYouTubeKey();

		expect(calls.map((c) => c.request)).toEqual(['POST /1/accounts/usr_me/settings/youtube-key-test']);
		expect(toast.error).toHaveBeenCalledWith('YouTube did not answer');
		expect(accountSettings.testingYoutubeKey).toBe(false);
	});
});

test('failed changes roll back before the next queued edit and failed key saves never celebrate', async () => {
	const { api } = await import('../api/client.js');
	vi.mocked(api.put).mockRejectedValueOnce(new Error('offline'));
	const first = accountSettings.save({ screenshotHelper: true });
	const second = accountSettings.save({ youtubeApi: false });
	expect(await first).toBe(false);
	expect(await second).toBe(true);
	expect(server.settings.screenshotHelper).toBe(false);
	server.putFails = true;
	toast.success.mockClear();
	accountSettings.youtubeKeyDraft = 'fake';
	await accountSettings.testYouTubeKey();
	expect(toast.success).not.toHaveBeenCalled();
});

test('a stale read, folder picker or queued save cannot follow an account switch', async () => {
	const { api } = await import('../api/client.js');
	const { vrchatAuth } = await import('../api/vrchat-auth.svelte.js');
	const read = vi.mocked(api.get).getMockImplementation()!;
	const pending = Promise.withResolvers<AccountSettings>();
	vi.mocked(api.get).mockImplementationOnce(read).mockImplementationOnce(read).mockReturnValueOnce(pending.promise);
	const old = accountSettings.load();
	await Promise.resolve();
	const picker = accountSettings.guard();
	vrchatAuth.ownerUserId = 'usr_b';
	server.settings = { ...initial, youtubeApiKey: 'second' };
	await accountSettings.load();
	pending.resolve(initial);
	await old;
	expect(accountSettings.youtubeKeyDraft).toBe('second');
	const save = accountSettings.save({ screenshotHelper: true });
	vrchatAuth.ownerUserId = 'usr_me';
	await accountSettings.load();
	expect(await save).toBe(false);
	expect(picker()).toBe(false);
	expect(calls.some((c) => c.request.startsWith('PUT'))).toBe(false);
});
