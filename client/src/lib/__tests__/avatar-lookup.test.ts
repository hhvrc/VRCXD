import { beforeEach, describe, expect, test, vi } from 'vitest';
import { avatarLookupOutcome, openAvatarFromImage } from '../content/avatar-lookup.js';

// The original's showAvatarAuthorDialog and refreshUserDialogAvatars(fileId).
describe('opening the avatar a picture shows', () => {
	test('a found avatar opens', () => {
		expect(avatarLookupOutcome({ avatarId: 'avtr_1', ownerId: 'usr_me' }, 'usr_other', 'usr_me')).toEqual({ avatarId: 'avtr_1' });
	});

	test('upstream #15 someone else owning it opens the owner', () => {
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

const { get, openAvatar, open, providers } = vi.hoisted(() => ({ get: vi.fn(), openAvatar: vi.fn(), open: vi.fn(), providers: vi.fn() }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/api/client.js', () => ({ api: { get } }));
vi.mock('#lib/people/user-dialog.svelte.js', () => ({ userDialog: { openAvatar, open } }));
vi.mock('#lib/content/avatar-providers.js', () => ({ avatarProviders: providers }));
const { vrchatAuth } = await import('../api/vrchat-auth.svelte.js');

describe('avatar image lookup', () => {
	const image = 'https://example.test/file_first/3/file';
	beforeEach(() => {
		vi.resetAllMocks();
		vrchatAuth.ownerUserId = 'usr_me';
		providers.mockReturnValue(['one', 'two']);
	});

	test('upstream #79 tries file lookups before matching the exact file in author results', async () => {
		get.mockResolvedValueOnce({ ownerId: 'usr_author' }).mockRejectedValueOnce(new Error('unsupported'))
			.mockResolvedValueOnce([{ id: 'avtr_wrong', imageUrl: image.replace('first', 'second') }])
			.mockResolvedValueOnce([{ id: 'avtr_wrong', imageUrl: image.replace('first', 'first2') }, { id: 'avtr_hit', imageUrl: image, name: 'Found' }]);
		const resolved = vi.fn();
		await openAvatarFromImage(image, 'usr_wearer', null, resolved);
		expect(get.mock.calls.slice(1).map((c) => c[1])).toEqual([{ provider: 'one', fileId: 'file_first' }, { provider: 'two', fileId: 'file_first' }, { provider: 'one', authorId: 'usr_author' }]);
		expect(openAvatar).toHaveBeenCalledWith('avtr_hit');
		expect(resolved).toHaveBeenCalledWith({ avatarName: 'Found', avatarId: 'avtr_hit', ownerId: 'usr_author' });
	});

	test('local hits and disabled databases never contact providers', async () => {
		get.mockResolvedValueOnce({ avatarId: 'avtr_local' }).mockResolvedValueOnce({});
		await openAvatarFromImage(image);
		expect(openAvatar).toHaveBeenCalledWith('avtr_local');
		providers.mockReturnValue([]);
		await openAvatarFromImage(image, 'usr_wearer', 'usr_author');
		expect(open).toHaveBeenCalledWith('usr_author');
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('a late provider hit cannot open a dialog for the next account', async () => {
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
