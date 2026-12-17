import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', () => ({ api: { get } }));

const { GroupMemberPager, MEMBER_PAGE } = await import('../groups/group-member-pager.svelte.js');

type Member = { userId: string; user?: { displayName: string } | null };

const base = '/1/accounts/usr_me/groups/grp_1';
const member = (userId: string, displayName = userId): Member => ({ userId, user: { displayName } });
const page = (prefix: string, count: number) => Array.from({ length: count }, (_, i) => member(`usr_${prefix}${i}`, `${prefix} ${i}`));

/** A pager over grp_1, with the loading flag and the errors it reports kept here. */
function pager(options: { pagesAreResults?: boolean } = {}) {
	const state = { loading: false, open: true, errors: [] as [unknown, boolean][] };
	const p = new GroupMemberPager<Member>(
		{
			base: () => base,
			groupId: () => 'grp_1',
			ownerId: () => 'usr_me',
			isOpen: () => state.open,
			isLoading: () => state.loading,
			setLoading: (loading) => (state.loading = loading),
			restart: async () => {
				p.restart('joinedAt:desc', null);
				await p.loadMore();
			},
			onError: (err, searching) => state.errors.push([err, searching])
		},
		options
	);
	return { p, state };
}

beforeEach(() => {
	get.mockReset();
});
afterEach(() => vi.useRealTimers());

describe('group member pager', () => {
	test('pages go on from the last offset, with the sort and role asked for', async () => {
		get.mockImplementation(async (_path: string, query: { offset: number }) => page(`p${query.offset}_`, query.offset === 0 ? MEMBER_PAGE : 5));
		const { p } = pager();
		p.restart('joinedAt:asc', 'grol_1');
		await p.loadMore();
		await p.loadMore();
		expect(get.mock.calls.map((c) => [c[0], c[1]])).toEqual([
			[`${base}/members`, { n: 100, offset: 0, sort: 'joinedAt:asc', roleId: 'grol_1' }],
			[`${base}/members`, { n: 100, offset: 100, sort: 'joinedAt:asc', roleId: 'grol_1' }]
		]);
		expect(p.loaded).toHaveLength(105);
		expect(p.done).toBe(true);
		await p.loadMore();
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('"Users With No Role" sends no role', async () => {
		get.mockResolvedValue([]);
		const { p } = pager();
		p.restart('joinedAt:desc', '');
		await p.loadMore();
		expect(get.mock.calls[0][1].roleId).toBeUndefined();
	});

	test("the account's own row is not shown twice when its page comes", async () => {
		get.mockResolvedValue([member('usr_me'), member('usr_a')]);
		const { p } = pager();
		p.restart('joinedAt:desc', null);
		p.loaded = [member('usr_me', 'Me')];
		await p.loadMore();
		expect(p.loaded.map((m) => m.userId)).toEqual(['usr_me', 'usr_a']);
		expect(p.loaded[0].user?.displayName).toBe('usr_me');
	});

	test('a failed page ends the list and is reported', async () => {
		const failure = new Error('refused');
		get.mockRejectedValue(failure);
		const { p, state } = pager();
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		expect(p.done).toBe(true);
		expect(state.errors).toEqual([[failure, false]]);
		expect(state.loading).toBe(false);
	});

	test('reading a page clears the search, and in one table shows the loaded members', async () => {
		get.mockResolvedValue(page('a', 3));
		const { p } = pager({ pagesAreResults: true });
		p.restart('joinedAt:desc', null);
		p.search = 'abc';
		await p.loadMore();
		expect(p.search).toBe('');
		expect(p.results).toHaveLength(3);
	});

	test('the pop-up keeps its results apart from the pages', async () => {
		get.mockResolvedValue(page('a', 3));
		const { p } = pager();
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		expect(p.results).toEqual([]);
	});

	test('a search under three characters shows nothing without asking', () => {
		vi.useFakeTimers();
		const { p } = pager();
		p.results = [member('usr_a')];
		p.search = 'ab';
		p.onSearch();
		vi.advanceTimersByTime(1000);
		expect(p.results).toEqual([]);
		expect(get).not.toHaveBeenCalled();
	});

	// Searching for a member who was there often found nobody: every key sent its own search, and a
	// slow answer for a few letters replaced the answer for the whole name.
	test('upstream #1934 a slow answer for an earlier query does not replace the later one', async () => {
		vi.useFakeTimers();
		let answerEarlier: (value: unknown) => void = () => {};
		get.mockImplementation((_path: string, query: { query: string }) =>
			query.query === 'ali' ? new Promise((resolve) => (answerEarlier = resolve)) : Promise.resolve({ results: [member('usr_alice', 'alice')] })
		);
		const { p, state } = pager();
		p.search = 'ali';
		p.onSearch();
		await vi.advanceTimersByTimeAsync(200);
		p.search = 'alice';
		p.onSearch();
		await vi.advanceTimersByTimeAsync(200);
		answerEarlier({ results: [] });
		await vi.advanceTimersByTimeAsync(0);
		expect(p.results.map((m) => m.userId)).toEqual(['usr_alice']);
		expect(state.loading).toBe(false);
	});

	// Typing in the moderation tool's member search found nothing.
	test('upstream #1353 the moderation tool’s one table shows what its search finds', async () => {
		vi.useFakeTimers();
		get.mockImplementation(async (path: string) => (path.endsWith('/search') ? { results: [member('usr_bob', 'Bob')] } : page('early', 3)));
		const { p, state } = pager({ pagesAreResults: true });
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		p.search = 'bob';
		p.onSearch();
		await vi.advanceTimersByTimeAsync(200);
		expect(get.mock.calls[1]).toEqual([`${base}/members/search`, { query: 'bob', n: 100, offset: 0 }]);
		expect(p.results.map((m) => m.userId)).toEqual(['usr_bob']);
		expect(state.loading).toBe(false);
	});

	test('upstream #527 #1934 rapid typing asks once, with the loaded members that match added', async () => {
		vi.useFakeTimers();
		get.mockResolvedValueOnce(page('alice', 2));
		const { p } = pager();
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		get.mockImplementation(async (_path: string, query: { query: string }) => ({ results: [member('usr_found', query.query)] }));
		for (const text of ['ali', 'alic', 'alice']) {
			p.search = text;
			p.onSearch();
			await vi.advanceTimersByTimeAsync(50);
		}
		await vi.advanceTimersByTimeAsync(200);
		expect(get).toHaveBeenCalledTimes(2);
		expect(get.mock.calls[1]).toEqual([`${base}/members/search`, { query: 'alice', n: 100, offset: 0 }]);
		expect(p.results.map((m) => m.userId)).toEqual(['usr_found', 'usr_alice0', 'usr_alice1']);
	});

	test('with no matches the next pages are read a second apart until one turns up', async () => {
		vi.useFakeTimers();
		get.mockImplementation(async (path: string, query: { offset: number }) => {
			if (path.endsWith('/search')) return { results: [] };
			return query.offset === 0 ? page('early', 100) : [member('usr_zed', 'Zed Late')];
		});
		const { p, state } = pager();
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		p.search = 'zed';
		p.onSearch();
		await vi.advanceTimersByTimeAsync(200);
		expect(p.results).toEqual([]);
		expect(state.loading).toBe(true);
		await vi.advanceTimersByTimeAsync(1000);
		expect(p.results.map((m) => m.userId)).toEqual(['usr_zed']);
		expect(p.search).toBe('zed');
		expect(state.loading).toBe(false);
	});

	test('a page the search reads that fails is reported as the search', async () => {
		vi.useFakeTimers();
		const failure = new Error('refused');
		get.mockImplementation(async (path: string, query: { offset: number }) => {
			if (path.endsWith('/search')) return { results: [] };
			if (query.offset === 0) return page('early', 100);
			throw failure;
		});
		const { p, state } = pager();
		p.restart('joinedAt:desc', null);
		await p.loadMore();
		p.search = 'zed';
		p.onSearch();
		await vi.advanceTimersByTimeAsync(1200);
		expect(state.errors).toEqual([[failure, true]]);
		expect(p.done).toBe(true);
	});

	test('stop drops a search that is still waiting', async () => {
		vi.useFakeTimers();
		const { p } = pager();
		p.search = 'alice';
		p.onSearch();
		p.stop();
		await vi.advanceTimersByTimeAsync(1000);
		expect(get).not.toHaveBeenCalled();
	});
});
