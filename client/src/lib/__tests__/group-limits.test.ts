import { describe, expect, test, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());
vi.mock('../api/client', async () => ({ api: { get }, accountPath: (await import('./helpers/mocks.js')).accountPath }));

const { DEFAULT_GROUP_LIMITS, groupLimits } = await import('../groups/group-limits');

// Upstream 0eff8ee2: Edit Group and the Roles dialog read MAX_LINKS, MAX_LANGUAGES and MAX_ROLES from
// VRChat's config, with 3, 3 and 50 when it has none.
describe('group limits', () => {
	test('the defaults are the original fallbacks', () => {
		expect(DEFAULT_GROUP_LIMITS).toMatchObject({ maxLinks: 3, maxLanguages: 3, maxRoles: 50 });
	});

	test('read once per account, and what the server leaves out keeps its default', async () => {
		get.mockReset().mockResolvedValue({ maxLinks: 5 });
		const first = await groupLimits('usr_a');
		await groupLimits('usr_a');
		expect(get).toHaveBeenCalledOnce();
		expect(get).toHaveBeenCalledWith('/1/accounts/usr_a/groups/limits');
		expect(first).toMatchObject({ maxLinks: 5, maxLanguages: 3, maxRoles: 50 });

		await groupLimits('usr_b');
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('a failed read reaches the caller and is tried again next time', async () => {
		get.mockReset().mockRejectedValueOnce(new Error('no session')).mockResolvedValueOnce({ maxRoles: 60 });
		await expect(groupLimits('usr_c')).rejects.toThrow('no session');
		await Promise.resolve();
		expect(await groupLimits('usr_c')).toMatchObject({ maxRoles: 60 });
	});
});
