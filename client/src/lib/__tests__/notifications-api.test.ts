import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { Notification } from '../api/types.js';
import { canBulk, canDeleteLog, canSelectRow, countByType, selectedLogRows } from '../notifications/notification-log.js';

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

describe('upstream #1977 accepting or declining several notifications on VRChat', () => {
	const rows = ['fr_1', 'fr_2', 'fr_3'].map((id) => row({ id, type: 'friendRequest', senderUserId: `usr_${id}` }));
	const path = (id: string, action = 'hide') => ({ request: `POST /1/accounts/usr_me/notifications/${id}/${action}`, body: {} });
	const isOpen = () => true;
	const refused = (status: number) =>
		new ApiError(502, { type: 'Vrchat.Upstream', title: 'VRChat returned an error', status: 502, detail: `VRChat PUT auth/user/notifications/x returned ${status}` }, `refused ${status}`);

	test('accept takes only open friend requests; decline takes what has a Decline button of its own', () => {
		const past = new Date(Date.now() - 1000).toISOString();
		const taken = (action: 'accept' | 'decline', fields: Partial<Notification>) => canBulk(action, row({ senderUserId: 'usr_a', ...fields }), 'usr_me');
		expect(taken('accept', { type: 'friendRequest' })).toBe(true);
		for (const type of ['invite', 'requestInvite', 'ignoredFriendRequest', 'group.invite', 'boop']) expect(taken('accept', { type })).toBe(false);
		for (const type of ['friendRequest', 'ignoredFriendRequest', 'invite', 'requestInvite']) expect(taken('decline', { type })).toBe(true);
		for (const type of ['group.invite', 'group.announcement', 'boop', 'inviteResponse', 'message']) expect(taken('decline', { type })).toBe(false);
		for (const fields of [{ hidden: true }, { expiresAt: past }, { senderUserId: 'usr_me' }]) {
			expect(taken('accept', { type: 'friendRequest', ...fields })).toBe(false);
			expect(taken('decline', { type: 'friendRequest', ...fields })).toBe(false);
		}
		expect(canBulk('decline', rows[0], undefined)).toBe(false);
	});

	test('a row can be picked when some bulk action takes it', () => {
		expect(canSelectRow(rows[0], 'usr_me')).toBe(true);
		expect(canSelectRow(row({ ...rows[0], hidden: true }), 'usr_me')).toBe(false);
		expect(canSelectRow(row({ type: 'group.announcement', hidden: true }), 'usr_me')).toBe(true);
	});

	test('the confirmation counts each type', () => {
		expect(countByType([rows[0], row({ type: 'invite' }), rows[1]])).toBe('Friend Request: 2\nInvite: 1');
	});

	test.each([['accept', 'accept'], ['decline', 'hide']] as const)('%s sends one request at a time', async (action, route) => {
		const answers: (() => void)[] = [];
		const wait = async (url: string, body?: unknown) => {
			calls.push({ request: `POST ${url}`, body });
			await new Promise<void>((resolve) => answers.push(resolve));
			return {};
		};
		for (let i = 0; i < rows.length; i++) vi.mocked(api.post).mockImplementationOnce(wait as typeof api.post);
		const progress: number[] = [];
		const run = notifications.runBulk(action, rows, { isOpen, onprogress: (n) => progress.push(n) });
		for (let i = 0; i < rows.length; i++) {
			await vi.waitFor(() => expect(answers).toHaveLength(i + 1));
			expect(calls).toHaveLength(i + 1);
			answers[i]();
		}
		expect(await run).toEqual({ total: 3, done: 3, skipped: 0, failed: [], unsent: 0 });
		expect(calls).toEqual(rows.map((n) => path(n.id, route)));
		expect(progress).toEqual([1, 2, 3]);
	});

	test('one VRChat refuses is reported and not sent again, and the rest go on', async () => {
		const handled: string[] = [];
		vi.mocked(api.post).mockRejectedValueOnce(refused(404));
		const outcome = await notifications.runBulk('decline', rows, { isOpen, onhandled: (n) => handled.push(n.id) });
		expect(outcome).toEqual({ total: 3, done: 2, skipped: 0, failed: [{ row: rows[0], message: 'refused 404' }], unsent: 0 });
		expect(handled).toEqual(['fr_2', 'fr_3']);
		expect(calls).toEqual([path('fr_2'), path('fr_3')]);
		expect(notifications.bulkSummary(outcome)).toBe('Done: 2 of 3. Failed: 1, still selected (refused 404).');
	});

	test.each([
		['a rate limit', refused(429)],
		['a VRChat outage', refused(503)],
		['a lost session', new ApiError(409, { type: 'Vrchat.SessionExpired', title: '', status: 409 }, 'log in again')],
		['an unreachable server', new ApiError(0, undefined, 'unreachable')]
	])('%s ends the run', async (_, error) => {
		vi.mocked(api.post).mockRejectedValueOnce(error);
		const outcome = await notifications.runBulk('accept', rows, { isOpen });
		expect(outcome).toMatchObject({ done: 0, failed: [{ row: rows[0] }], unsent: 2 });
		expect(calls).toEqual([]);
		expect(notifications.bulkSummary(outcome)).toContain('Not sent: 2, still selected.');
	});

	test('a row answered elsewhere since the confirmation is not sent', async () => {
		const handled: string[] = [];
		const outcome = await notifications.runBulk('accept', rows, { isOpen: (n) => n.id !== 'fr_2', onhandled: (n) => handled.push(n.id) });
		expect(outcome).toMatchObject({ done: 2, skipped: 1, unsent: 0 });
		expect(handled).toEqual(['fr_1', 'fr_2', 'fr_3']);
		expect(calls).toEqual([path('fr_1', 'accept'), path('fr_3', 'accept')]);
	});

	test('stopping, or switching accounts, sends nothing further', async () => {
		const controller = new AbortController();
		expect(await notifications.runBulk('decline', rows, { isOpen, signal: controller.signal, onhandled: () => controller.abort() })).toMatchObject({ done: 1, failed: [], unsent: 2 });
		expect(calls).toEqual([path('fr_1')]);

		calls.length = 0;
		expect(await notifications.runBulk('decline', rows, { isOpen, onhandled: () => (auth.account = 'usr_other') })).toMatchObject({ done: 1, unsent: 2 });
		expect(calls).toEqual([path('fr_1')]);
	});
});
