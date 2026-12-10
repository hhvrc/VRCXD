import { beforeEach, describe, expect, test, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));
const stored = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => stored.get(key) ?? null,
	setItem: (key: string, value: string) => void stored.set(key, value),
	removeItem: (key: string) => void stored.delete(key)
});
const fetchMock = vi.fn();
vi.stubGlobal('fetch', fetchMock);

const { api, ApiError, setServerToken, stopSharingGets } = await import('../api/client');

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

/** A fetch that answers when the test says so. */
function pending() {
	let answer: (response: Response) => void = () => {};
	let fail: (error: Error) => void = () => {};
	const promise = new Promise<Response>((resolve, reject) => {
		answer = resolve;
		fail = reject;
	});
	return { promise, answer, fail };
}

// The error a request fails with.
const failure = (request: Promise<unknown>) => request.then(() => { throw new Error('the request succeeded'); }, (e: InstanceType<typeof ApiError>) => e);

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

// Two parts of a page asking for the same thing at the same moment (the sidebar and a dialog, a
// dialog and its tab) send one request to the server and both get its answer.
describe('identical GETs under way', () => {
	beforeEach(() => {
		fetchMock.mockReset();
		stored.clear();
		setServerToken('token-a');
		stopSharingGets();
	});

	test('are sent once, and each caller gets its own copy of the answer', async () => {
		const reply = pending();
		fetchMock.mockReturnValueOnce(reply.promise);
		const first = api.get<{ name: string }>('/1/worlds/wrld_a');
		const second = api.get<{ name: string }>('/1/worlds/wrld_a');
		reply.answer(json({ name: 'A' }));
		const [a, b] = await Promise.all([first, second]);
		expect(fetchMock).toHaveBeenCalledTimes(1);
		expect(a).toEqual({ name: 'A' });
		expect(b).toEqual({ name: 'A' });
		a.name = 'changed';
		expect(b.name).toBe('A');
	});

	test('are told apart by their query and by the token they go with', async () => {
		fetchMock.mockImplementation(async () => json([]));
		await Promise.all([api.get('/1/users', { n: 1 }), api.get('/1/users', { n: 2 }), api.get('/1/users?n=1')]);
		expect(fetchMock).toHaveBeenCalledTimes(2);

		fetchMock.mockClear();
		const asA = api.get('/1/users');
		setServerToken('token-b');
		const asB = api.get('/1/users');
		await Promise.all([asA, asB]);
		expect(fetchMock).toHaveBeenCalledTimes(2);
		expect(fetchMock.mock.calls.map(([, init]) => (init as RequestInit & { headers: Record<string, string> }).headers.VrcxToken)).toEqual(['token-a', 'token-b']);
	});

	test('fail for every caller when the server refuses', async () => {
		const reply = pending();
		fetchMock.mockReturnValueOnce(reply.promise);
		const first = failure(api.get('/1/users/usr_x'));
		const second = failure(api.get('/1/users/usr_x'));
		reply.answer(json({ type: 'User.NotFound', title: 'Not found', status: 404, detail: 'No such user' }, 404));
		const [a, b] = await Promise.all([first, second]);
		expect(fetchMock).toHaveBeenCalledTimes(1);
		for (const error of [a, b]) {
			expect(error).toBeInstanceOf(ApiError);
			expect([error.status, error.type, error.message]).toEqual([404, 'User.NotFound', 'No such user']);
		}
	});

	test('fail for every caller when the server cannot be reached', async () => {
		const reply = pending();
		fetchMock.mockReturnValueOnce(reply.promise);
		const first = failure(api.get('/1/users'));
		const second = failure(api.get('/1/users'));
		reply.fail(new TypeError('Failed to fetch'));
		const [a, b] = await Promise.all([first, second]);
		expect([a.status, b.status]).toEqual([0, 0]);
		expect(a.message).toContain("Couldn't reach the server");
	});

	test('are not kept: the same GET after the answer goes to the server again', async () => {
		fetchMock.mockImplementation(async () => json({ n: fetchMock.mock.calls.length }));
		expect(await api.get('/1/me')).toEqual({ n: 1 });
		expect(await api.get('/1/me')).toEqual({ n: 2 });
		expect(fetchMock).toHaveBeenCalledTimes(2);
	});

	test('are not joined by a GET asked for after a write', async () => {
		const before = pending();
		fetchMock.mockReturnValueOnce(before.promise).mockImplementation(async () => new Response(null, { status: 204 }));
		const stale = api.get('/1/worlds/wrld_a');
		await api.put('/1/worlds/wrld_a', { name: 'B' });
		fetchMock.mockImplementation(async () => json({ name: 'B' }));
		const fresh = api.get('/1/worlds/wrld_a');
		before.answer(json({ name: 'A' }));
		expect(await stale).toEqual({ name: 'A' });
		expect(await fresh).toEqual({ name: 'B' });
		expect(fetchMock.mock.calls.filter(([, init]) => (init as RequestInit).method === 'GET')).toHaveLength(2);
	});

	test('are not joined once something changed on the server (a live event)', async () => {
		const before = pending();
		fetchMock.mockReturnValueOnce(before.promise).mockImplementation(async () => json({ name: 'B' }));
		const stale = api.get('/1/worlds/wrld_a');
		stopSharingGets();
		const fresh = api.get('/1/worlds/wrld_a');
		before.answer(json({ name: 'A' }));
		await flush();
		expect(await stale).toEqual({ name: 'A' });
		expect(await fresh).toEqual({ name: 'B' });
		expect(fetchMock).toHaveBeenCalledTimes(2);
	});

	test('a write is never shared', async () => {
		fetchMock.mockImplementation(async () => json({}));
		await Promise.all([api.post('/1/things', { a: 1 }), api.post('/1/things', { a: 1 })]);
		expect(fetchMock).toHaveBeenCalledTimes(2);
	});
});
