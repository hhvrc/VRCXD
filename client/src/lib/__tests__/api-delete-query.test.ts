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

const { api, setServerToken } = await import('../api/client');

// A DELETE takes its query as GET and POST do, so the favourites' local removals no longer write
// the query string by hand. The server reads it the same either way.
describe('api.delete', () => {
	beforeEach(() => {
		fetchMock.mockReset();
		fetchMock.mockResolvedValue(new Response(null, { status: 204 }));
		setServerToken('token-a');
	});

	test('sends its query, encoded, and no body', async () => {
		await api.delete('/1/accounts/usr_me/favorites/local', { type: 'Avatar', targetId: 'avtr_1', group: 'My & Best+' });
		const [url, init] = fetchMock.mock.calls[0];
		expect(init.method).toBe('DELETE');
		expect(init.body).toBeUndefined();
		const sent = new URL(url, 'http://host');
		expect(sent.pathname).toBe('/1/accounts/usr_me/favorites/local');
		expect(Object.fromEntries(sent.searchParams)).toEqual({ type: 'Avatar', targetId: 'avtr_1', group: 'My & Best+' });
	});

	test('without a query it is the path alone', async () => {
		await api.delete('/1/accounts/usr_me/favorites/avtr_1');
		expect(fetchMock.mock.calls[0][0]).toBe('/1/accounts/usr_me/favorites/avtr_1');
	});
});
