import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
const post = vi.fn();
const toastError = vi.fn();
vi.mock('#lib/api/client.js', () => ({
	api: { get: (...args: unknown[]) => get(...args), post: (...args: unknown[]) => post(...args) },
	accountPath: (owner: string, rest = '') => `/1/accounts/${encodeURIComponent(owner)}${rest}`
}));
const auth = vi.hoisted(() => ({ vrchatAuth: { ownerUserId: 'usr_me' as string | null } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => auth);
vi.mock('#lib/helpers/feedback.js', () => ({ toastError: (...args: unknown[]) => toastError(...args) }));

const { exploreInstances: explore } = await import('../instances/explore-instances.svelte.js');

// The original's useExploreInstances (upstream 0ab47294): what the page asks the server for, and
// when. Each request here is one request to VRChat (ExploreInstancesTests on the server), so the
// counts are the page's VRChat budget.

const SHELVES = '/1/accounts/usr_me/explore/shelves';
const content = (id: string) => `${SHELVES}/${id}/content`;
const shelf = (id: string, kind = 'instanceDiscover', priority = 0, pageSize?: number) => ({
	id,
	type: 'ContentShelf',
	isEnabled: true,
	priority,
	data: { title: id, contentSource: { kind, pagination: pageSize ? { pageSize } : undefined } }
});
const instances = (...ids: string[]) => ids.map((id) => ({ id, location: `${id}:1` }));
const settle = () => vi.waitFor(() => expect(explore.isLoading || explore.shelves.some((s) => s.isLoading)).toBe(false));

/** Answers the shelves and each shelf's pages, by cursor. */
function serve(shelves: unknown[], pages: Record<string, Record<string, unknown>> = {}) {
	get.mockImplementation((path: string, query?: { nextCursor?: string }) => {
		if (path === SHELVES) return Promise.resolve(shelves);
		const id = path.slice(SHELVES.length + 1, -'/content'.length);
		const page = pages[id]?.[query?.nextCursor ?? ''];
		return page ? Promise.resolve(page) : Promise.reject(new Error(`no page ${id} ${query?.nextCursor ?? ''}`));
	});
}

beforeEach(async () => {
	get.mockReset();
	post.mockReset();
	toastError.mockReset();
	vi.spyOn(console, 'error').mockImplementation(() => {});
	// Another account clears what the last test left, as switching accounts does.
	auth.vrchatAuth.ownerUserId = null;
	explore.ensureLoaded();
	auth.vrchatAuth.ownerUserId = 'usr_me';
});

describe('opening the page', () => {
	test('reads the shelves once and the first page of the tab it lands on, and nothing else', async () => {
		serve([shelf('ip_events', 'calendarDiscover', 1), shelf('ip_popular', 'instanceDiscover', 2, 12), shelf('ip_new', 'instanceDiscover', 3)], {
			ip_popular: { '': { results: instances('wrld_a', 'wrld_b'), nextCursor: 'cursor_5' } }
		});

		explore.ensureLoaded();
		await settle();

		expect(get.mock.calls).toEqual([[SHELVES], [content('ip_popular'), {}]]);
		expect(explore.hasLoaded).toBe(true);
		expect(explore.activeShelfId).toBe('ip_popular');
		expect(explore.instanceShelves.map((s) => s.shelf.id)).toEqual(['ip_popular', 'ip_new']);
		expect(explore.eventShelves.map((s) => s.shelf.id)).toEqual(['ip_events']);
		expect(explore.isEventShelfActive).toBe(false);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_a', 'wrld_b']);
		expect(explore.activeShelf?.nextCursor).toBe('cursor_5');
	});

	test('coming back to the page, or a dashboard panel beside it, asks for nothing again', async () => {
		serve([shelf('ip_popular')], { ip_popular: { '': { results: instances('wrld_a') } } });
		explore.ensureLoaded();
		await settle();
		get.mockClear();

		explore.ensureLoaded();
		explore.ensureLoaded();
		await settle();

		expect(get).not.toHaveBeenCalled();
	});

	test('opening it twice while the shelves are being read reads them once', async () => {
		serve([shelf('ip_popular')], { ip_popular: { '': { results: [] } } });

		explore.ensureLoaded();
		explore.ensureLoaded();
		await settle();

		expect(get.mock.calls.filter(([path]) => path === SHELVES)).toHaveLength(1);
	});

	test('shelves that could not be read are said so and tried again on the next visit', async () => {
		get.mockRejectedValueOnce(new Error('VRChat is down'));
		explore.ensureLoaded();
		await settle();

		expect(toastError).toHaveBeenCalledTimes(1);
		expect(explore.hasLoaded).toBe(false);
		expect(explore.shelves).toEqual([]);

		serve([shelf('ip_popular')], { ip_popular: { '': { results: instances('wrld_a') } } });
		explore.ensureLoaded();
		await settle();
		expect(explore.activeShelf?.items).toHaveLength(1);
	});

	test('signed out, nothing is asked', async () => {
		auth.vrchatAuth.ownerUserId = null;
		explore.ensureLoaded();
		await settle();
		expect(get).not.toHaveBeenCalled();
	});

	test("another account does not see the last one's shelves, and reads its own", async () => {
		serve([shelf('ip_popular')], { ip_popular: { '': { results: instances('wrld_a') } } });
		explore.ensureLoaded();
		await settle();

		auth.vrchatAuth.ownerUserId = 'usr_other';
		get.mockReset();
		get.mockImplementation((path: string) => Promise.resolve(path.endsWith('/shelves') ? [] : { results: [] }));
		explore.ensureLoaded();
		expect(explore.shelves).toEqual([]);
		await settle();

		expect(get.mock.calls).toEqual([['/1/accounts/usr_other/explore/shelves']]);
		expect(explore.activeShelf).toBeUndefined();
	});
});

describe('choosing a shelf', () => {
	beforeEach(async () => {
		serve([shelf('ip_popular', 'instanceDiscover', 1, 12), shelf('ip_new', 'instanceDiscover', 2), shelf('ip_events', 'calendarDiscover', 3)], {
			ip_popular: {
				'': { results: instances('wrld_a', 'wrld_b'), nextCursor: 'cursor_5' },
				cursor_5: { results: instances('wrld_c'), nextCursor: 'cursor_17' },
				cursor_17: { results: instances('wrld_d') }
			},
			ip_new: { '': { results: instances('wrld_n') } },
			ip_events: { '': { results: [{ id: 'cal_1', ownerId: 'grp_1', startsAt: '2026-12-01T18:00:00.000Z', userInterest: { isFollowing: false } }] } }
		});
		explore.ensureLoaded();
		await settle();
		get.mockClear();
	});

	test('another tab reads its first page once, and going back and forth reads nothing more', async () => {
		explore.selectShelf('ip_new');
		await settle();
		explore.selectShelf('ip_popular');
		explore.selectShelf('ip_new');
		await settle();

		expect(get.mock.calls).toEqual([[content('ip_new'), {}]]);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_n']);
	});

	test('an events shelf is not a tab, and its events are its content', async () => {
		explore.selectShelf('ip_events');
		await settle();

		expect(get.mock.calls).toEqual([[content('ip_events'), {}]]);
		expect(explore.isEventShelfActive).toBe(true);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['cal_1']);
	});

	test("Load more asks for the next page with the shelf's page size and the cursor, and adds it", async () => {
		await explore.loadShelfContent(explore.activeShelf!, { append: true });

		expect(get.mock.calls).toEqual([[content('ip_popular'), { n: 12, nextCursor: 'cursor_5' }]]);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_a', 'wrld_b', 'wrld_c']);
		expect(explore.activeShelf?.nextCursor).toBe('cursor_17');
	});

	test('the last page ends Load more', async () => {
		await explore.loadShelfContent(explore.activeShelf!, { append: true });
		await explore.loadShelfContent(explore.activeShelf!, { append: true });

		expect(get.mock.calls.map(([, query]) => query)).toEqual([
			{ n: 12, nextCursor: 'cursor_5' },
			{ n: 12, nextCursor: 'cursor_17' }
		]);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_a', 'wrld_b', 'wrld_c', 'wrld_d']);
		expect(explore.activeShelf?.nextCursor).toBeNull();
	});

	test('Refresh reads the open shelf from its first page and drops the pages loaded after it', async () => {
		await explore.loadShelfContent(explore.activeShelf!, { append: true });
		get.mockClear();

		explore.refresh();
		await settle();

		expect(get.mock.calls).toEqual([[content('ip_popular'), {}]]);
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_a', 'wrld_b']);
		expect(explore.activeShelf?.nextCursor).toBe('cursor_5');
	});

	test('a shelf that fails to load says so, keeps what it showed, and Refresh tries it again', async () => {
		get.mockRejectedValueOnce(new Error('VRChat refused'));
		await explore.loadShelfContent(explore.activeShelf!, { append: true });

		expect(explore.activeShelf).toMatchObject({ error: true, isLoading: false, nextCursor: 'cursor_5' });
		expect(explore.activeShelf?.items.map((i) => i.id)).toEqual(['wrld_a', 'wrld_b']);

		explore.refresh();
		await settle();
		expect(explore.activeShelf?.error).toBe(false);
	});

	test('following an event asks once and shows the event as VRChat then has it', async () => {
		explore.selectShelf('ip_events');
		await settle();
		get.mockClear();
		post.mockResolvedValue({ id: 'cal_1', userInterest: { isFollowing: true } });

		await explore.followEvent(explore.activeShelf!, explore.activeShelf!.items[0] as never);

		expect(post.mock.calls).toEqual([['/1/accounts/usr_me/calendar/grp_1/cal_1/follow', { isFollowing: true }]]);
		expect(get).not.toHaveBeenCalled();
		expect(explore.activeShelf?.items[0]).toMatchObject({ id: 'cal_1', ownerId: 'grp_1', userInterest: { isFollowing: true } });
	});

	test('a follow VRChat refuses is said so and changes nothing', async () => {
		explore.selectShelf('ip_events');
		await settle();
		post.mockRejectedValue(new Error('refused'));

		await explore.followEvent(explore.activeShelf!, explore.activeShelf!.items[0] as never);

		expect(toastError).toHaveBeenCalledTimes(1);
		expect(explore.activeShelf?.items[0]).toMatchObject({ userInterest: { isFollowing: false } });
	});
});

describe('with no shelf', () => {
	test('Refresh reads the shelves again', async () => {
		serve([]);
		explore.ensureLoaded();
		await settle();
		get.mockClear();

		explore.refresh();
		await settle();

		expect(get.mock.calls).toEqual([[SHELVES]]);
	});
});
