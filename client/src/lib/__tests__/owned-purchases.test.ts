import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
vi.mock('#lib/api/client.js', async () => ({
	api: { get: (...args: unknown[]) => get(...args) },
	accountPath: (await import('./helpers/mocks.js')).accountPath
}));
type LiveListener = (event: { event: { case: string; value: { contentType?: string; balance?: bigint; accountId: string } } }) => void;
const live = vi.hoisted(() => ({ listeners: [] as LiveListener[], reconnects: new Set<() => void>() }));
vi.mock('#lib/api/live.svelte.js', () => ({
	onReconnect: (listener: () => void) => {
		live.reconnects.add(listener);
		return () => live.reconnects.delete(listener);
	},
	onLiveEvent: (listener: LiveListener) => {
		live.listeners.push(listener);
		return () => {};
	}
}));

const { watchOwnedPurchases, ensureOwnedPurchases, ownedPurchases, refreshOwnedPurchases } = await import('../content/owned-purchases.svelte.js');
const { refreshCredits, credits } = await import('../content/credits.svelte.js');
const { OWNED_PURCHASES_MAX_AGE_MS, ownedPurchasesAreStale } = await import('../content/store-purchase.js');

// The original keeps the purchases in its user store (getAllProductPurchases) and reads them at
// login, hourly, after a purchase and on an inventory change. Each read here is every page of
// economy/purchases plus the balance at VRChat, so the counts are the pop-ups' VRChat budget.

const OWNED = (account: string) => `/1/accounts/${account}/purchases/owned`;
const inventoryChanged = (accountId: string) => live.listeners.forEach((l) => l({ event: { case: 'contentRefresh', value: { contentType: 'inventory', accountId } } }));

beforeEach(() => {
	vi.useFakeTimers();
	get.mockReset();
	get.mockResolvedValue({ purchases: [{ listingId: 'prod_a', buyerId: 'usr_me', purchaseActive: true }], balance: 40 });
});

afterEach(() => {
	vi.useRealTimers();
});

describe('owned purchases', () => {
	test('are stale when never read or an hour old', () => {
		expect(ownedPurchasesAreStale(undefined, 0)).toBe(true);
		expect(ownedPurchasesAreStale(1000, 1000 + OWNED_PURCHASES_MAX_AGE_MS - 1)).toBe(false);
		expect(ownedPurchasesAreStale(1000, 1000 + OWNED_PURCHASES_MAX_AGE_MS)).toBe(true);
	});

	test('opening a store tab again and again reads them once, and gives the balance', async () => {
		await Promise.all([ensureOwnedPurchases('usr_me'), ensureOwnedPurchases('usr_me')]);
		await ensureOwnedPurchases('usr_me');
		expect(get.mock.calls.map((c) => c[0])).toEqual([OWNED('usr_me')]);
		expect(ownedPurchases('usr_me')).toHaveLength(1);
		expect(credits.get('usr_me')).toBe(40);
	});

	test('they are read again after an hour, after a purchase, and for another account', async () => {
		await ensureOwnedPurchases('usr_hour');
		vi.advanceTimersByTime(OWNED_PURCHASES_MAX_AGE_MS);
		await ensureOwnedPurchases('usr_hour');
		await refreshOwnedPurchases('usr_hour');
		await ensureOwnedPurchases('usr_other');
		expect(get.mock.calls.map((c) => c[0])).toEqual([OWNED('usr_hour'), OWNED('usr_hour'), OWNED('usr_hour'), OWNED('usr_other')]);
	});

	test('an inventory change re-reads a held account once in five seconds, and no other account', async () => {
		await ensureOwnedPurchases('usr_inv');
		get.mockClear();
		inventoryChanged('usr_inv');
		inventoryChanged('usr_inv');
		inventoryChanged('usr_never_read');
		vi.advanceTimersByTime(4999);
		expect(get).not.toHaveBeenCalled();
		await vi.advanceTimersByTimeAsync(1);
		expect(get.mock.calls.map((c) => c[0])).toEqual([OWNED('usr_inv')]);
	});

	test('reconnecting refreshes only mounted stores and drops queued pre-reconnect work', async () => {
		const close = watchOwnedPurchases('usr_closed');
		close();
		const first = watchOwnedPurchases('usr_open');
		const second = watchOwnedPurchases('usr_open');
		await ensureOwnedPurchases('usr_open');
		inventoryChanged('usr_open');
		inventoryChanged('usr_closed');
		get.mockClear();
		live.reconnects.forEach((listener) => listener());
		await vi.advanceTimersByTimeAsync(5000);
		expect(get.mock.calls.map((c) => c[0])).toEqual([OWNED('usr_open')]);
		expect(credits.has('usr_closed')).toBe(false);
		await ensureOwnedPurchases('usr_closed');
		expect(get).toHaveBeenLastCalledWith(OWNED('usr_closed'));
		first();
		second();
	});

	test('a late purchase response cannot replace a new read or stop its callers sharing it', async () => {
		const old = Promise.withResolvers<unknown>();
		const fresh = Promise.withResolvers<unknown>();
		get.mockReturnValueOnce(old.promise).mockReturnValueOnce(fresh.promise);
		const stale = refreshOwnedPurchases('usr_gap');
		live.reconnects.forEach((listener) => listener());
		const current = refreshOwnedPurchases('usr_gap');
		old.resolve({ purchases: [{ listingId: 'prod_old' }], balance: 90 });
		await stale;
		expect(ownedPurchases('usr_gap')).toEqual([]);
		expect(credits.has('usr_gap')).toBe(false);
		expect(ensureOwnedPurchases('usr_gap')).toBe(current);
		fresh.resolve({ purchases: [{ listingId: 'prod_new' }], balance: 20 });
		await current;
		expect(credits.get('usr_gap')).toBe(20);
		expect(ownedPurchases('usr_gap')[0].listingId).toBe('prod_new');
	});

	test('live credits win over either older response, independently per account', async () => {
		const a = refreshCredits('usr_profile');
		const b = refreshOwnedPurchases('usr_shop');
		const c = refreshCredits('usr_other');
		for (const accountId of ['usr_profile', 'usr_shop'])
			live.listeners.forEach((l) => l({ event: { case: 'credits', value: { accountId, balance: 15n } } }));
		await Promise.all([a, b, c]);
		expect(credits.get('usr_profile')).toBe(15);
		expect(credits.get('usr_shop')).toBe(15);
		expect(credits.get('usr_other')).toBe(40);
	});

	test('a failed read keeps what was held', async () => {
		await ensureOwnedPurchases('usr_fail');
		get.mockRejectedValueOnce(new Error('offline'));
		const error = vi.spyOn(console, 'error').mockImplementation(() => {});
		await refreshOwnedPurchases('usr_fail');
		error.mockRestore();
		expect(ownedPurchases('usr_fail')).toHaveLength(1);
	});
});
