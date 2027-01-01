import { beforeEach, describe, expect, test, vi } from 'vitest';
import { setRemoteAvatarLookup } from '../content/avatar-providers.js';
import { avatarLookupOutcome, openAvatarFromImage } from '../content/avatar-lookup.js';

// The original's showAvatarAuthorDialog and refreshUserDialogAvatars(fileId).
describe('opening the avatar a picture shows', () => {
	test('a found avatar opens', () => {
		expect(avatarLookupOutcome({ avatarId: 'avtr_1', ownerId: 'usr_me' }, 'usr_other', 'usr_me')).toEqual({ avatarId: 'avtr_1' });
	});

	test('upstream #15 #109 someone else owning it opens the owner', () => {
		expect(avatarLookupOutcome({ ownerId: 'usr_author' }, 'usr_other', 'usr_me')).toEqual({ ownerId: 'usr_author' });
	});

	test('an own upload that was not found says so', () => {
		expect(avatarLookupOutcome({ ownerId: 'usr_me' }, 'usr_other', 'usr_me')).toEqual({ warning: 'Own avatar not found' });
	});

	test('the wearer owning it, or no owner, is private or not found', () => {
		expect(avatarLookupOutcome({ ownerId: 'usr_other' }, 'usr_other', 'usr_me')).toEqual({ warning: 'Avatar is private or not found' });
		expect(avatarLookupOutcome({}, 'usr_other', 'usr_me')).toEqual({ warning: 'Avatar is private or not found' });
	});
});

const { get, openAvatar, open, settings } = vi.hoisted(() => ({ get: vi.fn(), openAvatar: vi.fn(), open: vi.fn(), settings: new Map<string, unknown>() }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/api/client.js', () => ({ api: { get } }));
vi.mock('#lib/people/user-dialog.svelte.js', () => ({ userDialog: { openAvatar, open } }));
vi.mock('#lib/settings/settings-storage.js', () => ({
	readSetting: (key: string, fallback: unknown) => settings.has(key) ? settings.get(key) : fallback,
	storeSetting: (key: string, value: unknown) => settings.set(key, value)
}));
const { vrchatAuth } = await import('../api/vrchat-auth.svelte.js');

describe('avatar image lookup', () => {
	const image = 'https://example.test/file_first/3/file';
	beforeEach(() => {
		vi.resetAllMocks();
		vrchatAuth.ownerUserId = 'usr_me';
		settings.clear();
		settings.set('VRCX_avatarRemoteDatabaseProviderList', ['one', 'two']);
	});

	test('upstream #79 tries file lookups before matching the exact file in author results', async () => {
		settings.set('VRCX_avatarRemoteDatabase', true);
		get.mockResolvedValueOnce({ ownerId: 'usr_author' }).mockRejectedValueOnce(new Error('unsupported'))
			.mockResolvedValueOnce([{ id: 'avtr_wrong', imageUrl: image.replace('first', 'second') }])
			.mockResolvedValueOnce([{ id: 'avtr_wrong', imageUrl: image.replace('first', 'first2') }, { id: 'avtr_hit', imageUrl: image, name: 'Found' }]);
		const resolved = vi.fn();
		await openAvatarFromImage(image, 'usr_wearer', null, resolved);
		expect(get.mock.calls.slice(1).map((c) => c[1])).toEqual([{ provider: 'one', fileId: 'file_first' }, { provider: 'two', fileId: 'file_first' }, { provider: 'one', authorId: 'usr_author' }]);
		expect(openAvatar).toHaveBeenCalledWith('avtr_hit');
		expect(resolved).toHaveBeenCalledWith({ avatarName: 'Found', avatarId: 'avtr_hit', ownerId: 'usr_author' });
	});

	test('a saved provider list alone never sends file or author IDs', async () => {
		get.mockResolvedValue({ ownerId: 'usr_author' });
		await openAvatarFromImage(image, 'usr_wearer');
		expect(open).toHaveBeenCalledWith('usr_author');
		expect(get).toHaveBeenCalledTimes(1);
	});

	test('revoking access during a lookup stops further providers and author fallback', async () => {
		setRemoteAvatarLookup(true);
		get.mockResolvedValueOnce({ ownerId: 'usr_author' }).mockImplementationOnce(async () => {
			setRemoteAvatarLookup(false);
			return [];
		});
		await openAvatarFromImage(image, 'usr_wearer');
		expect(open).toHaveBeenCalledWith('usr_author');
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('local hits and disabled databases never contact providers', async () => {
		setRemoteAvatarLookup(true);
		get.mockResolvedValueOnce({ avatarId: 'avtr_local' }).mockResolvedValueOnce({});
		await openAvatarFromImage(image);
		expect(openAvatar).toHaveBeenCalledWith('avtr_local');
		setRemoteAvatarLookup(false);
		await openAvatarFromImage(image, 'usr_wearer', 'usr_author');
		expect(open).toHaveBeenCalledWith('usr_author');
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('a late provider hit cannot open a dialog for the next account', async () => {
		setRemoteAvatarLookup(true);
		get.mockResolvedValueOnce({}).mockImplementationOnce(async () => {
			vrchatAuth.ownerUserId = 'usr_next';
			return [{ id: 'avtr_late' }];
		});
		await openAvatarFromImage(image);
		expect(openAvatar).not.toHaveBeenCalled();
		expect(open).not.toHaveBeenCalled();
		expect(get).toHaveBeenCalledTimes(2);
	});
});
