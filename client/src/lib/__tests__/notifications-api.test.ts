import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { Notification } from '../api/types.js';
import { canDeleteLog, selectedLogRows } from '../notifications/notification-log.js';

const warning = vi.hoisted(() => vi.fn());
vi.mock('svelte-sonner', () => ({ toast: { warning } }));
vi.mock('#lib/helpers/feedback.js', () => ({ toastError: vi.fn() }));
const calls = vi.hoisted(() => [] as { request: string; body?: unknown }[]);
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: {
		post: vi.fn(async (path: string, body?: unknown) => (calls.push({ request: `POST ${path}`, body }), {})),
		upload: vi.fn(),
		delete: vi.fn(async (path: string) => (calls.push({ request: `DELETE ${path}` }), {}))
	}
}));
const auth = vi.hoisted(() => ({ account: 'usr_me' }));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/${auth.account}${rest}` }));
vi.mock('../people/invites-api.js', () => ({ inviteToLocation: vi.fn(async (userId: string, location: string) => calls.push({ request: `INVITE ${userId}`, body: location })) }));

const notifications = await import('../notifications/notifications-api.js');
const { respondAction } = await import('../notifications/notification-meta.js');

const row = (fields: Partial<Notification>): Notification => ({ id: 'not_1', version: 1, type: 'message', message: '', seen: false, hidden: false, createdAt: '', ...fields });

beforeEach(() => {
	calls.length = 0;
	auth.account = 'usr_me';
});

// The routes and bodies are the server's contract (the account's notifications controller).
describe('notification actions', () => {
	test('accept, hide, delete and respond go to the notification', async () => {
		const n = row({ id: 'not/1', type: 'friendRequest' });
		await notifications.acceptNotification(n);
		await notifications.hideNotification(n);
		await notifications.deleteNotification(n);
		await notifications.respondToNotification(n, { type: 'accept', data: 'x', text: 'Accept' });
		await notifications.refreshNotifications();

		expect(calls).toEqual([
			{ request: 'POST /1/accounts/usr_me/notifications/not%2F1/accept', body: {} },
			{ request: 'POST /1/accounts/usr_me/notifications/not%2F1/hide', body: {} },
			{ request: 'DELETE /1/accounts/usr_me/notifications/not%2F1' },
			{ request: 'POST /1/accounts/usr_me/notifications/not%2F1/respond', body: { responseType: 'accept', responseData: 'x' } },
			{ request: 'POST /1/accounts/usr_me/notifications/refresh', body: {} }
		]);
	});

	test('invite on a request invites the sender, then hides the request', async () => {
		await notifications.inviteAndHide(row({ type: 'requestInvite', senderUserId: 'usr_a' }), 'wrld_1:1');

		expect(calls).toEqual([
			{ request: 'INVITE usr_a', body: 'wrld_1:1' },
			{ request: 'POST /1/accounts/usr_me/notifications/not_1/hide', body: {} }
		]);
	});

	test('invite sends nothing without a location or a sender', async () => {
		await notifications.inviteAndHide(row({ type: 'requestInvite', senderUserId: 'usr_a' }), null);
		await notifications.inviteAndHide(row({ type: 'requestInvite' }), 'wrld_1:1');

		expect(calls).toEqual([]);
	});
});

// The original's NotificationItem: what answering with a response does.
describe('respond action', () => {
	test('a link to something the app shows opens it in the app', () => {
		expect(respondAction(row({}), { type: 'link', data: 'group:grp_1', text: 'View' })).toEqual({ kind: 'navigate', href: '/group?id=grp_1' });
	});

	test('a web link opens outside', () => {
		expect(respondAction(row({}), { type: 'link', data: 'https://vrchat.com', text: 'Open' })).toEqual({ kind: 'external', link: 'https://vrchat.com' });
	});

	test("a boop's reply opens the boop dialog; a reply on anything else is sent", () => {
		expect(respondAction(row({ type: 'boop' }), { type: 'reply', data: '', text: 'Reply', icon: 'reply' })).toEqual({ kind: 'boop' });
		expect(respondAction(row({ type: 'invite' }), { type: 'reply', data: '', text: 'Reply', icon: 'reply' })).toEqual({ kind: 'respond' });
	});
});

const { api, ApiError } = await import('../api/client.js');
const { inviteToLocation } = await import('../people/invites-api.js');

test.each(['invite', 'plain', 'photo'])('a successful %s with failed cleanup can retry only the hide', async (type) => {
	const n = row({ type: 'requestInvite', senderUserId: 'usr_a' });
	warning.mockClear();
	if (type === 'invite') {
		vi.mocked(api.post).mockRejectedValueOnce(new Error('refused'));
		await notifications.inviteAndHide(n, 'wrld_a:1');
		expect(calls).toHaveLength(1);
	} else {
		vi.mocked(type === 'photo' ? api.upload : api.post).mockResolvedValueOnce({ hidden: false });
		await notifications.replyToInvite(n, 2, type === 'photo' ? new Blob() : null);
	}
	expect(warning).toHaveBeenCalledOnce();
	calls.length = 0;
	warning.mock.calls[0][1].action.onClick();
	expect(calls).toEqual([{ request: 'POST /1/accounts/usr_me/notifications/not_1/hide', body: {} }]);
});

test('failed sends never hide and expired confirmations send nothing', async () => {
	const n = row({ type: 'requestInvite', senderUserId: 'usr_a' });
	vi.mocked(inviteToLocation).mockRejectedValueOnce(new Error('refused'));
	await expect(notifications.inviteAndHide(n, 'wrld_a:1')).rejects.toThrow('refused');
	n.expiresAt = new Date(Date.now()).toISOString();
	await expect(notifications.inviteAndHide(n, 'wrld_a:1')).rejects.toThrow();
	await expect(notifications.replyToInvite(n, 1, null)).rejects.toThrow();
	expect(calls).toEqual([]);
});

describe('upstream #1977 deleting several notifications from the log', () => {
	const rows = ['not_1', 'not_2', 'not_3'].map((id) => row({ id, type: 'group.announcement' }));
	const path = (id: string) => ({ request: `DELETE /1/accounts/usr_me/notifications/${id}` });

	test('only listed rows that may leave the log are taken, never a friend request', () => {
		const requests = [row({ id: 'fr', type: 'friendRequest' }), row({ id: 'ifr', type: 'ignoredFriendRequest' })];
		expect(requests.some(canDeleteLog)).toBe(false);
		// not_3 is picked but a filter hides it; not_1 is listed but not picked.
		expect(selectedLogRows([rows[0], rows[1], ...requests], new Set(['not_2', 'not_3', 'fr', 'ifr'])).map((n) => n.id)).toEqual(['not_2']);
	});

	test('each is one log deletion in turn, and nothing is hidden or answered on VRChat', async () => {
		const done: string[] = [];
		await notifications.deleteNotifications(rows, (n) => {
			expect(calls).toHaveLength(done.length + 1);
			done.push(n.id);
		});
		expect(done).toEqual(['not_1', 'not_2', 'not_3']);
		expect(calls).toEqual(done.map(path));
	});

	test('one already gone is passed over; another failure stops the rest and is thrown', async () => {
		const done: string[] = [];
		vi.mocked(api.delete).mockRejectedValueOnce(new ApiError(404, undefined, 'gone'));
		await notifications.deleteNotifications(rows.slice(0, 2), (n) => done.push(n.id));
		expect(done).toEqual(['not_1', 'not_2']);

		calls.length = done.length = 0;
		vi.mocked(api.delete).mockRejectedValueOnce(new ApiError(500, undefined, 'broken'));
		await expect(notifications.deleteNotifications(rows, (n) => done.push(n.id))).rejects.toThrow('broken');
		expect(done).toEqual([]);
		expect(calls).toEqual([]);
	});

	test("switching accounts stops it, so no row is asked of the other account's log", async () => {
		const done: string[] = [];
		await notifications.deleteNotifications(rows, (n) => {
			done.push(n.id);
			auth.account = 'usr_other';
		});
		expect(done).toEqual(['not_1']);
		expect(calls).toEqual([path('not_1')]);
	});
});
