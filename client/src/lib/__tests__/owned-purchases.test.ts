import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
vi.mock('#lib/api/client.js', () => ({
	api: { get: (...args: unknown[]) => get(...args) },
	accountPath: (owner: string, rest = '') => `/1/accounts/${encodeURIComponent(owner)}${rest}`
}));
type LiveListener = (event: { event: { case: string; value: { contentType?: string; accountId: string } } }) => void;
const live = vi.hoisted(() => ({ listeners: [] as LiveListener[] }));
vi.mock('#lib/api/live.svelte.js', () => ({
	onLiveEvent: (listener: LiveListener) => {
		live.listeners.push(listener);
		return () => {};
	}
}));

const { ensureOwnedPurchases, ownedPurchases, refreshOwnedPurchases } = await import('../content/owned-purchases.svelte.js');
const { credits } = await import('../content/credits.svelte.js');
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

	test('a failed read keeps what was held', async () => {
		await ensureOwnedPurchases('usr_fail');
		get.mockRejectedValueOnce(new Error('offline'));
		const error = vi.spyOn(console, 'error').mockImplementation(() => {});
		await refreshOwnedPurchases('usr_fail');
		error.mockRestore();
		expect(ownedPurchases('usr_fail')).toHaveLength(1);
	});
});
