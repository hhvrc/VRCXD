import { beforeEach, describe, expect, test, vi } from 'vitest';

type Call = { request: string; body: unknown };
const calls = vi.hoisted(() => [] as Call[]);
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: {
		post: vi.fn(async (path: string, body?: unknown) => (calls.push({ request: `POST ${path}`, body }), {})),
		upload: vi.fn(async (path: string, form: FormData) => (calls.push({ request: `UPLOAD ${path}`, body: Object.fromEntries([...form.entries()].map(([key, value]) => [key, typeof value === 'string' ? value : 'file'])) }), {}))
	}
}));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/usr_me${rest}` }));

const invites = await import('../people/invites-api.js');

const location = 'wrld_1:123~private(usr_me)';
const photo = new Blob(['x'], { type: 'image/png' });

beforeEach(() => {
	calls.length = 0;
});

// The routes and bodies are the server's contract (UserActions and InvitePhotos).
describe('invites requests', () => {
	test('an invite carries the location, the world name and the message slot', async () => {
		await invites.sendInvite('usr_a', location, 'The Black Cat');
		await invites.sendInvite('usr_a', location, 'The Black Cat', { messageSlot: 3 });

		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/invites/usr_a', body: { location, worldName: 'The Black Cat', messageSlot: null } },
			{ request: 'POST /1/accounts/usr_me/invites/usr_a', body: { location, worldName: 'The Black Cat', messageSlot: 3 } }
		]);
	});

	test('an invite with a picture goes as a form to the photo route', async () => {
		await invites.sendInvite('usr_a', location, 'The Black Cat', { messageSlot: 0, photo });
		await invites.sendInvite('usr_a', location, 'The Black Cat', { photo });

		expect(calls).toEqual([
			{ request: 'UPLOAD /1/accounts/usr_me/invites/usr_a/photo', body: { image: 'file', location, worldName: 'The Black Cat', messageSlot: '0' } },
			{ request: 'UPLOAD /1/accounts/usr_me/invites/usr_a/photo', body: { image: 'file', location, worldName: 'The Black Cat' } }
		]);
	});

	test('an invite request is plain, with a message, or with a message and a picture', async () => {
		await invites.requestInvite('usr_a');
		await invites.requestInvite('usr_a', { requestSlot: 2 });
		await invites.requestInvite('usr_a', { requestSlot: 2, photo: null });
		await invites.requestInvite('usr_a', { requestSlot: 2, photo });

		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/invite-requests/usr_a', body: {} },
			{ request: 'POST /1/accounts/usr_me/invite-requests/usr_a', body: { requestSlot: 2 } },
			{ request: 'POST /1/accounts/usr_me/invite-requests/usr_a', body: { requestSlot: 2 } },
			{ request: 'UPLOAD /1/accounts/usr_me/invite-requests/usr_a/photo', body: { image: 'file', requestSlot: '2' } }
		]);
	});

	test('a boop sends its emoji, or none', async () => {
		await invites.sendBoop('usr_a', 'default_wave');
		await invites.sendBoop('usr_a', '');
		await invites.sendBoop('usr_a');

		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/users/usr_a/boop', body: { emojiId: 'default_wave' } },
			{ request: 'POST /1/accounts/usr_me/users/usr_a/boop', body: { emojiId: null } },
			{ request: 'POST /1/accounts/usr_me/users/usr_a/boop', body: { emojiId: null } }
		]);
	});

	test('ids are escaped, so one with a slash cannot reach another route', async () => {
		await invites.sendInvite('usr_a/photo', location, '');
		await invites.sendBoop('usr_a/x');

		expect(calls.map((call) => call.request)).toEqual(['POST /1/accounts/usr_me/invites/usr_a%2Fphoto', 'POST /1/accounts/usr_me/users/usr_a%2Fx/boop']);
	});
});
