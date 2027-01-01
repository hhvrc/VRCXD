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
// The world lookup the invite waits for: wrld_1 has a name, any other world cannot be fetched.
const asked = vi.hoisted(() => [] as string[]);
vi.mock('../people/names.svelte.js', () => ({ worldNames: { load: async (id: string) => (asked.push(id), id === 'wrld_1' ? 'The Black Cat' : undefined) } }));

const invites = await import('../people/invites-api.js');

const location = 'wrld_1:123~private(usr_me)';
const photo = new Blob(['x'], { type: 'image/png' });

beforeEach(() => {
	calls.length = 0;
	asked.length = 0;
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

	// The friends sidebar, a favorite friend's menu and the answer to an invite request sent the
	// world id as the name. The original's friendInvite and handleInvite send `args.ref.name`.
	test('an invite to a location looks the world up and sends its name, never its id', async () => {
		await invites.inviteToLocation('usr_a', location);
		await invites.inviteToLocation('usr_a', location, { messageSlot: 1 });

		expect(asked).toEqual(['wrld_1', 'wrld_1']);
		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/invites/usr_a', body: { location, worldName: 'The Black Cat', messageSlot: null } },
			{ request: 'POST /1/accounts/usr_me/invites/usr_a', body: { location, worldName: 'The Black Cat', messageSlot: 1 } }
		]);
	});

	test('an invite to a world whose name cannot be found goes without one', async () => {
		await invites.inviteToLocation('usr_a', 'wrld_2:456');

		expect(asked).toEqual(['wrld_2']);
		expect(calls).toEqual([{ request: 'POST /1/accounts/usr_me/invites/usr_a', body: { location: 'wrld_2:456', worldName: '', messageSlot: null } }]);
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
