import { beforeEach, describe, expect, test, vi } from 'vitest';
import { ApiError } from '../api/client.js';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (actual) => ({ ...(await actual<typeof import('#lib/api/client.js')>()), api: { get } }));

const { getStoredOrFresh } = await import('../api/stored-or-fresh.js');

const notFound = () => new ApiError(404, undefined, 'Not found');
const failed = () => new ApiError(500, undefined, 'Server error');

beforeEach(() => {
	get.mockReset();
});

describe('stored or fresh', () => {
	test('the stored row is enough when there is one', async () => {
		get.mockResolvedValueOnce({ id: 'wrld_1' });
		expect(await getStoredOrFresh('/1/worlds/wrld_1', 'usr_me')).toEqual({ id: 'wrld_1' });
		expect(get.mock.calls).toEqual([['/1/worlds/wrld_1']]);
	});

	test('without a stored row VRChat is asked through the account', async () => {
		get.mockRejectedValueOnce(notFound()).mockResolvedValueOnce({ id: 'wrld_1' });
		expect(await getStoredOrFresh('/1/worlds/wrld_1', 'usr_me', { onlyWhenMissing: true })).toEqual({ id: 'wrld_1' });
		expect(get.mock.calls[1]).toEqual(['/1/worlds/wrld_1', { refresh: true, account: 'usr_me' }]);
	});

	test('only when missing, another failure is thrown without asking VRChat', async () => {
		const failure = failed();
		get.mockRejectedValueOnce(failure);
		await expect(getStoredOrFresh('/1/worlds/wrld_1', 'usr_me', { onlyWhenMissing: true })).rejects.toBe(failure);
		expect(get).toHaveBeenCalledTimes(1);
	});

	test('otherwise any failure asks VRChat', async () => {
		get.mockRejectedValueOnce(failed()).mockResolvedValueOnce({ displayName: 'Alice' });
		expect(await getStoredOrFresh('/1/users/usr_a', 'usr_me')).toEqual({ displayName: 'Alice' });
	});

	test('the account can go with the first read too', async () => {
		get.mockResolvedValueOnce({});
		await getStoredOrFresh('/1/users/usr_a', 'usr_me', { storedWithAccount: true });
		expect(get.mock.calls[0]).toEqual(['/1/users/usr_a', { account: 'usr_me' }]);
	});

	test("VRChat's failure is thrown unless it may fail", async () => {
		const failure = failed();
		get.mockRejectedValueOnce(notFound()).mockRejectedValueOnce(failure);
		await expect(getStoredOrFresh('/1/avatars/avtr_1', 'usr_me')).rejects.toBe(failure);
		get.mockRejectedValueOnce(notFound()).mockRejectedValueOnce(failed());
		expect(await getStoredOrFresh('/1/avatars/avtr_1', 'usr_me', { onlyWhenMissing: true, freshMayFail: true })).toBeUndefined();
	});
});
