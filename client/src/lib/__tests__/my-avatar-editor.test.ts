import { beforeEach, expect, test, vi } from 'vitest';
import { MyAvatarEditor } from '../avatars/my-avatar-editor.svelte.js';

const get = vi.hoisted(() => vi.fn());
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: { get }
}));

const avatar = { id: 'avtr_cat', authorId: 'usr_me', tags: ['author_tag_cat', 'content_gore'], styles: { primary: 'Anime' } };
const editor = () => new MyAvatarEditor(() => 'usr_me');
beforeEach(() => { get.mockReset(); });

test('editing styles loads the current styles and VRChat tags for the selected avatar only', async () => {
	const edit = editor();
	get.mockResolvedValue({ avatar });
	await edit.styles(avatar.id);
	expect(get).toHaveBeenCalledExactlyOnceWith('/1/accounts/usr_me/avatars/avtr_cat/details');
	expect(edit.stylesAvatar).toEqual(avatar);
	expect(edit.path).toBe('/1/accounts/usr_me/avatars/avtr_cat');
});

test('a missing or foreign avatar cannot open a blank styles editor', async () => {
	const edit = editor();
	for (const value of [null, { ...avatar, authorId: 'usr_other' }, { ...avatar, id: 'avtr_other' }]) {
		get.mockResolvedValue({ avatar: value });
		await expect(edit.styles(avatar.id)).rejects.toThrow();
		expect(edit.stylesAvatar).toBeUndefined();
	}
});

test('picking an image keeps its target when a previous styles request finishes', async () => {
	const edit = editor();
	get.mockResolvedValue({ avatar });
	const pending = edit.styles(avatar.id);
	edit.image({ id: 'avtr_dog', name: 'Dog', tags: [], platforms: [], isStub: false, imageUrl: 'https://example.test/dog.png' });
	await pending;
	expect(edit.stylesAvatar).toBeUndefined();
	expect(edit.path).toBe('/1/accounts/usr_me/avatars/avtr_dog');
	expect(edit.imageUrl).toBe('https://example.test/dog.png');
	expect(get).toHaveBeenCalledTimes(1);
});

test('switching accounts before details arrive discards the previous owner’s editor', async () => {
	let owner = 'usr_me';
	const edit = new MyAvatarEditor(() => owner);
	get.mockResolvedValue({ avatar });
	const pending = edit.styles(avatar.id);
	owner = 'usr_other';
	await pending;
	expect(edit.stylesAvatar).toBeUndefined();
});
