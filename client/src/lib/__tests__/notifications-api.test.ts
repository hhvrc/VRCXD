import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { Notification } from '../api/types.js';
import { canBulk, canDeleteLog, canSelectRow, canSend, countByType, countLabels, groupChoices, selectedLogRows, stillOpen, type BulkRequest } from '../notifications/notification-log.js';

const warning = vi.hoisted(() => vi.fn());
const toastedError = vi.hoisted(() => vi.fn());
vi.mock('svelte-sonner', () => ({ toast: { warning, error: toastedError } }));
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
vi.mock('../people/invites-api.js', () => ({
	sendInvite: vi.fn(async (userId: string, location: string) => calls.push({ request: `INVITE ${userId}`, body: location })),
	sendBoop: vi.fn(async (userId: string, emoji: string) => calls.push({ request: `BOOP ${userId}`, body: emoji }))
}));
const loadName = vi.hoisted(() => vi.fn(async () => 'World'));
vi.mock('../people/names.svelte.js', () => ({ worldNames: { load: loadName, get: () => 'World' } }));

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
			{ request: 'POST /1/accounts/usr_me/notifications/not%2F1/respond', body: { responseType: 'accept', responseData: 'x', reportFailure: true } },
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
const { sendBoop, sendInvite } = await import('../people/invites-api.js');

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
	vi.mocked(sendInvite).mockRejectedValueOnce(new Error('refused'));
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
		expect(await run).toEqual({ total: 3, done: 3, skipped: 0, failed: [], uncertain: [], unhidden: [], unsent: 0 });
		expect(calls).toEqual(rows.map((n) => path(n.id, route)));
		expect(progress).toEqual([1, 2, 3]);
	});

	test('one VRChat refuses is reported and not sent again, and the rest go on', async () => {
		const handled: string[] = [];
		vi.mocked(api.post).mockRejectedValueOnce(refused(404));
		const outcome = await notifications.runBulk('decline', rows, { isOpen, onhandled: (n) => handled.push(n.id) });
		expect(outcome).toEqual({ total: 3, done: 2, skipped: 0, failed: [{ row: rows[0], message: 'refused 404' }], uncertain: [], unhidden: [], unsent: 0 });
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

describe('upstream #1977 answering several invites with one saved message', () => {
	const rows = ['inv_1', 'inv_2', 'inv_3'].map((id) => row({ id, type: 'invite', senderUserId: `usr_${id}` }));
	const reply = { reply: 'invite', slot: 4, photo: null } satisfies BulkRequest;
	const sent = (id: string) => ({ request: `POST /1/accounts/usr_me/notifications/${id}/invite-response`, body: { responseSlot: 4 } });
	const isOpen = () => true;

	test('invites and invite requests are never answered in one run, nor one that is closed or your own', () => {
		expect(canSend(reply, rows[0], 'usr_me')).toBe(true);
		expect(canSend({ ...reply, reply: 'requestInvite' }, rows[0], 'usr_me')).toBe(false);
		expect(canSend({ ...reply, reply: 'requestInvite' }, row({ type: 'requestInvite', senderUserId: 'usr_a' }), 'usr_me')).toBe(true);
		for (const fields of [{ type: 'requestInvite' }, { type: 'inviteResponse' }, { hidden: true }, { expiresAt: '2000-01-01T00:00:00Z' }, { senderUserId: 'usr_me' }])
			expect(canSend(reply, row({ ...rows[0], ...fields }), 'usr_me')).toBe(false);
		expect(canSend(reply, rows[0], undefined)).toBe(false);
	});

	test('each gets the chosen message once, and the server does the hiding', async () => {
		expect(await notifications.runBulk(reply, rows, { isOpen })).toMatchObject({ done: 3, unhidden: [], uncertain: [], unsent: 0 });
		expect(calls).toEqual(rows.map((n) => sent(n.id)));
	});

	test('a picture goes with every reply', async () => {
		vi.mocked(api.upload).mockClear();
		await notifications.runBulk({ ...reply, photo: new Blob(['x']) }, rows.slice(0, 2), { isOpen });
		const uploads = vi.mocked(api.upload).mock.calls;
		expect(uploads.map(([path]) => path)).toEqual(['inv_1', 'inv_2'].map((id) => `/1/accounts/usr_me/notifications/${id}/invite-response/photo`));
		for (const [, form] of uploads) {
			expect(form.get('responseSlot')).toBe('4');
			expect(form.get('image')).toBeInstanceOf(Blob);
		}
		expect(calls).toEqual([]);
	});

	test('one sent but not hidden counts as sent, and is reported without a toast of its own', async () => {
		warning.mockClear();
		const handled: string[] = [];
		vi.mocked(api.post).mockResolvedValueOnce({ hidden: false });
		const outcome = await notifications.runBulk(reply, rows, { isOpen, onhandled: (n) => handled.push(n.id) });
		expect(outcome).toMatchObject({ done: 3, failed: [], unhidden: [rows[0]] });
		expect(handled).toEqual(['inv_1', 'inv_2', 'inv_3']);
		expect(warning).not.toHaveBeenCalled();
		expect(notifications.bulkSummary(outcome)).toBe('Done: 3 of 3. Sent, but the notification could not be hidden: 1.');
	});

	const upstream = (detail: string) => new ApiError(502, { type: 'Vrchat.Upstream', title: '', status: 502, detail }, 'refused');
	test.each([
		['no answer from the server', new ApiError(0, undefined, 'unreachable')],
		['a server error', new ApiError(500, undefined, 'broken')],
		['a VRChat outage', upstream('VRChat POST invite/x/response returned 503')],
		['a refusal without a status', upstream('no answer')]
	])('%s ends the run and does not leave the row ready to be sent twice', async (_, error) => {
		const handled: string[] = [];
		vi.mocked(api.post).mockRejectedValueOnce(error);
		const outcome = await notifications.runBulk(reply, rows, { isOpen, onhandled: (n) => handled.push(n.id) });
		expect(outcome).toMatchObject({ done: 0, failed: [], uncertain: [{ row: rows[0] }], unsent: 2 });
		expect(handled).toEqual(['inv_1']);
		expect(calls).toEqual([]);
		expect(notifications.bulkSummary(outcome)).toContain('May have been sent, so not selected any more: 1');
	});

	test.each([
		['a rate limit', upstream('VRChat POST invite/x/response returned 429')],
		['a lost session', new ApiError(409, { type: 'Vrchat.SessionExpired', title: '', status: 409 }, 'log in again')]
	])('%s was surely not sent, so the row stays to be sent later', async (_, error) => {
		const handled: string[] = [];
		vi.mocked(api.post).mockRejectedValueOnce(error);
		const outcome = await notifications.runBulk(reply, rows, { isOpen, onhandled: (n) => handled.push(n.id) });
		expect(outcome).toMatchObject({ failed: [{ row: rows[0] }], uncertain: [], unsent: 2 });
		expect(handled).toEqual([]);
	});
});

describe('upstream #1977 sending the same group response for several notifications', () => {
	const answer = (type: string, data: string, icon = 'check', text = type) => ({ type, data, icon, text });
	const request = (id: string, fields: Partial<Notification> = {}) =>
		row({ id, version: 2, type: 'group.joinRequest', senderUserId: 'grp_a', responses: [answer('accept', `yes-${id}`), answer('block', `block-${id}`, 'ban')], ...fields });
	const rows = [request('one'), request('two')];
	const keyOf = (n: Notification, text: string) => groupChoices([n], 'usr_me').find((c) => c.text === text)!.key;

	test('the picked rows are offered by the button they share, never across types', () => {
		const invite = request('three', { type: 'group.invite' });
		expect(groupChoices([...rows, invite], 'usr_me').map((c) => [c.type, c.text, c.destructive, c.rows.map((n) => n.id)])).toEqual([
			['group.joinRequest', 'accept', false, ['one', 'two']],
			['group.joinRequest', 'block', true, ['one', 'two']],
			['group.invite', 'accept', false, ['three']],
			['group.invite', 'block', true, ['three']]
		]);
	});

	test('links, replies, responses listed twice, transfers, other notices and closed rows are not offered', () => {
		const left = [
			request('link', { responses: [answer('link', 'group:grp_a')] }),
			request('reply', { responses: [answer('reply', '', 'reply')] }),
			request('twice', { responses: [answer('accept', 'a'), answer('accept', 'b')] }),
			request('none', { responses: null }),
			request('transfer', { type: 'group.transfer' }),
			request('boop', { type: 'boop' }),
			request('moderation', { type: 'moderation.warning.group' }),
			request('expired', { expiresAt: '2000-01-01T00:00:00Z' }),
			request('hidden', { hidden: true })
		];
		expect(groupChoices(left, 'usr_me')).toEqual([]);
		expect(groupChoices(rows, undefined)).toEqual([]);
	});

	test("each row is answered with its own response's data", async () => {
		const outcome = await notifications.runBulk({ respond: keyOf(rows[0], 'accept') }, rows, { isOpen: () => true });
		expect(outcome).toMatchObject({ done: 2, failed: [], unsent: 0 });
		expect(calls).toEqual(['one', 'two'].map((id) => ({ request: `POST /1/accounts/usr_me/notifications/${id}/respond`, body: { responseType: 'accept', responseData: `yes-${id}`, reportFailure: true } })));
	});

	test('a row that is gone, closed or offers another answer than the confirmed one is not sent', () => {
		const accept = { respond: keyOf(rows[0], 'accept') };
		const open = (current: Notification | undefined) => stillOpen(accept, rows[0], current, 'usr_me');
		expect(open({ ...rows[0], seen: true })).toBe(true);
		expect(open(undefined)).toBe(false);
		expect(open(request('one', { hidden: true }))).toBe(false);
		expect(open(request('one', { responses: [] }))).toBe(false);
		expect(open(request('one', { responses: [answer('accept', 'other')] }))).toBe(false);
		expect(stillOpen('decline', rows[0], row({ type: 'invite', senderUserId: 'usr_a' }), 'usr_me')).toBe(true);
	});

	test('a confirmation names the first groups and counts the rest', () => {
		expect(countLabels(['A', 'B', 'A', 'C', 'D'], 2)).toBe('A: 2\nB: 1\n+2');
	});
});

describe('upstream #1977 inviting back and booping back several at once', () => {
	const refused = (status: number) => new ApiError(502, { type: 'Vrchat.Upstream', title: '', status: 502, detail: `VRChat POST x returned ${status}` }, `refused ${status}`);
	const request = (id: string, sender: string) => row({ id, type: 'requestInvite', senderUserId: sender });
	const boop = (id: string, sender: string) => row({ id, type: 'boop', senderUserId: sender });
	const hide = (id: string) => ({ request: `POST /1/accounts/usr_me/notifications/${id}/hide`, body: {} });
	const isOpen = () => true;
	const here = 'wrld_1:1';

	test('only open rows of the kind, from somebody else, are taken', () => {
		expect(canSend({ invite: here }, request('a', 'usr_a'), 'usr_me')).toBe(true);
		expect(canSend({ invite: '' }, request('a', 'usr_a'), 'usr_me')).toBe(false);
		expect(canSend({ invite: here }, request('a', 'usr_me'), 'usr_me')).toBe(false);
		expect(canSend({ invite: here }, row({ type: 'requestInvite' }), 'usr_me')).toBe(false);
		expect(canSend({ invite: here }, row({ type: 'invite', senderUserId: 'usr_a' }), 'usr_me')).toBe(false);
		expect(canSend({ boop: '' }, boop('a', 'usr_a'), 'usr_me')).toBe(true);
		expect(canSend({ boop: '' }, row({ type: 'boop', link: 'user:usr_a' }), 'usr_me')).toBe(true);
		expect(canSend({ boop: '' }, row({ type: 'boop' }), 'usr_me')).toBe(false);
		const closed = { ...boop('a', 'usr_a'), hidden: true };
		expect(canSend({ boop: '' }, closed, 'usr_me')).toBe(false);
		expect(canSend({ boop: '', again: true }, closed, 'usr_me')).toBe(true);
	});

	test('a person who asked twice gets one invite, and both requests are hidden', async () => {
		const outcome = await notifications.runBulk({ invite: here }, [request('a1', 'usr_a'), request('b', 'usr_b'), request('a2', 'usr_a')], { isOpen });
		expect(outcome).toMatchObject({ done: 3, unhidden: [], unsent: 0 });
		expect(calls).toEqual([{ request: 'INVITE usr_a', body: here }, hide('a1'), { request: 'INVITE usr_b', body: here }, hide('b'), hide('a2')]);
	});

	test('an invite that went out but could not be hidden is not reported as failed', async () => {
		vi.mocked(api.post).mockRejectedValueOnce(refused(500));
		const rows = [request('a', 'usr_a'), request('b', 'usr_b')];
		expect(await notifications.runBulk({ invite: here }, rows, { isOpen })).toMatchObject({ done: 2, failed: [], unhidden: [rows[0]] });
	});

	test('leaving the instance ends the run', async () => {
		let there = true;
		const outcome = await notifications.runBulk({ invite: here }, [request('a', 'usr_a'), request('b', 'usr_b')], { isOpen, proceed: () => there, onhandled: () => (there = false) });
		expect(outcome).toMatchObject({ done: 1, unsent: 1 });
		expect(calls.map((c) => c.request)).not.toContain('INVITE usr_b');
	});

	test("switching accounts while the world's name loads sends nothing, alone or in bulk", async () => {
		const switching = async () => ((auth.account = 'usr_other'), 'World');
		loadName.mockImplementationOnce(switching);
		await notifications.inviteAndHide(request('a', 'usr_a'), here);
		auth.account = 'usr_me';
		loadName.mockImplementationOnce(switching);
		expect(await notifications.runBulk({ invite: here }, [request('a', 'usr_a')], { isOpen })).toMatchObject({ done: 0, unsent: 1 });
		expect(calls).toEqual([]);
	});

	test('one invite is not sent once you left', async () => {
		await expect(notifications.inviteAndHide(request('a', 'usr_a'), here, () => false)).rejects.toThrow('no longer in the instance');
		expect(calls).toEqual([]);
	});

	test('a person who booped twice gets one boop, also when their other row is closed by then', async () => {
		let sent = false;
		const outcome = await notifications.runBulk({ boop: 'default_wave' }, [boop('a1', 'usr_a'), boop('a2', 'usr_a')], { isOpen: () => !sent, onhandled: () => (sent = true) });
		expect(outcome).toMatchObject({ done: 2, skipped: 0 });
		expect(calls).toEqual([{ request: 'BOOP usr_a', body: 'default_wave' }]);
	});

	test('a refused boop is tried once per person, and can be sent again though its row is closed', async () => {
		vi.mocked(sendBoop).mockRejectedValueOnce(refused(403));
		const rows = [boop('a1', 'usr_a'), boop('a2', 'usr_a'), boop('b', 'usr_b')];
		const outcome = await notifications.runBulk({ boop: '' }, rows, { isOpen });
		expect(outcome).toMatchObject({ done: 1, failed: [{ row: rows[0] }, { row: rows[1] }] });
		expect(calls).toEqual([{ request: 'BOOP usr_b', body: '' }]);

		calls.length = 0;
		const closed = outcome.failed.map((f) => ({ ...f.row, hidden: true }));
		expect(await notifications.runBulk({ boop: '', again: true }, closed, { isOpen })).toMatchObject({ done: 2, skipped: 0 });
		expect(calls).toEqual([{ request: 'BOOP usr_a', body: '' }]);
	});

	test('a boop or invite that may have arrived ends the run or says so, and is not offered again', async () => {
		vi.mocked(sendBoop).mockRejectedValueOnce(refused(503));
		const rows = [boop('a', 'usr_a'), boop('b', 'usr_b')];
		expect(await notifications.runBulk({ boop: '' }, rows, { isOpen })).toMatchObject({ failed: [], uncertain: [{ row: rows[0] }], unsent: 1 });
		vi.mocked(sendInvite).mockRejectedValueOnce(new ApiError(0, undefined, 'unreachable'));
		await expect(notifications.inviteAndHide(request('a', 'usr_a'), here)).rejects.toThrow('may have been sent');
		expect(calls).toEqual([]);
	});

	test('one refused boop offers a retry, for the same account only; one that may have arrived does not', async () => {
		toastedError.mockClear();
		vi.mocked(sendBoop).mockRejectedValueOnce(refused(429));
		await notifications.boopBack(boop('a', 'usr_a'), 'default_wave');
		const retry = toastedError.mock.calls[0][1].action.onClick;
		auth.account = 'usr_other';
		retry();
		expect(calls).toEqual([]);
		auth.account = 'usr_me';
		retry();
		expect(calls).toEqual([{ request: 'BOOP usr_a', body: 'default_wave' }]);

		toastedError.mockClear();
		vi.mocked(sendBoop).mockRejectedValueOnce(refused(503));
		await expect(notifications.boopBack(boop('b', 'usr_b'), '')).rejects.toThrow('may have been sent');
		expect(toastedError).not.toHaveBeenCalled();
		await expect(notifications.boopBack(row({ type: 'boop' }), '')).rejects.toThrow('who sent it');
	});
});

test('a second click while a notification is being answered sends nothing, and a failure frees it', async () => {
	let fail = (_: Error) => {};
	const work = vi.fn(() => new Promise<void>((_, reject) => (fail = reject)));
	const first = notifications.once(row({}), work);
	await notifications.once(row({}), work);
	expect(work).toHaveBeenCalledTimes(1);
	expect(await notifications.runBulk('decline', [row({ type: 'invite' })], { isOpen: () => true })).toMatchObject({ done: 0, skipped: 1 });
	expect(calls).toEqual([]);
	fail(new Error('refused'));
	await expect(first).rejects.toThrow('refused');
	const later = vi.fn(async () => {});
	await notifications.once(row({}), later);
	expect(later).toHaveBeenCalledOnce();
});
