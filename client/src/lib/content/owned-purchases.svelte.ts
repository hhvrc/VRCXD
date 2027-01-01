import { SvelteMap } from 'svelte/reactivity';
import { accountPath, api } from '#lib/api/client.js';
import { onLiveEvent, onReconnect } from '#lib/api/live.svelte.js';
import { balanceReader } from '#lib/content/credits.svelte.js';
import { ownedPurchasesAreStale, type StorePurchase } from '#lib/content/store-purchase.js';

// The original's user store keeps the account's purchases (getAllProductPurchases) and reads them at
// login, once an hour, after a purchase and when VRChat says the inventory changed. Reading them
// costs VRChat a request for every 50 purchases, so the pop-ups share this one copy instead of each
// asking again whenever a tab is opened.

type Owned = { purchases: StorePurchase[]; fetchedAt: number };

const owned = new SvelteMap<string, Owned>();
const loading = new Map<string, Promise<void>>();
let generation = 0;

/** The account's purchases as last read; empty until the first read is back. */
export function ownedPurchases(accountId: string): StorePurchase[] {
	return owned.get(accountId)?.purchases ?? [];
}

/** Reads the purchases and the balance again. Calls made while a read is under way share it. */
export function refreshOwnedPurchases(accountId: string): Promise<void> {
	const running = loading.get(accountId);
	if (running) return running;
	const started = generation;
	const acceptBalance = balanceReader(accountId);
	const read = (async () => {
		try {
			const result = await api.get<{ purchases?: StorePurchase[]; balance?: number | null }>(accountPath(accountId, '/purchases/owned'));
			if (generation !== started) return;
			owned.set(accountId, { purchases: result.purchases ?? [], fetchedAt: Date.now() });
			acceptBalance(result.balance);
		} catch (err) {
			console.error('Failed to load purchases', err);
		} finally {
			if (generation === started) loading.delete(accountId);
		}
	})();
	loading.set(accountId, read);
	return read;
}

/** Reads the purchases unless a copy under an hour old is held, as the original's hourly refresh. */
export function ensureOwnedPurchases(accountId: string): Promise<void> {
	if (!accountId) return Promise.resolve();
	return ownedPurchasesAreStale(owned.get(accountId)?.fetchedAt, Date.now()) ? refreshOwnedPurchases(accountId) : Promise.resolve();
}

// The original's refreshOwnedItems: an inventory content-refresh (a bundle consumed, an item bought)
// re-reads the purchases, at most every 5 seconds. Only an account whose purchases are held is read.
const pending = new Map<string, ReturnType<typeof setTimeout>>();
onReconnect(() => {
	generation++;
	for (const timer of pending.values()) clearTimeout(timer);
	pending.clear();
	loading.clear();
	owned.clear();
});

/** An open store catches up immediately. Closed stores wait for the next visit. */
export function watchOwnedPurchases(accountId: string) {
	const read = () => void ensureOwnedPurchases(accountId);
	read();
	return onReconnect(read);
}

onLiveEvent((event) => {
	if (event.event.case !== 'contentRefresh' || event.event.value.contentType !== 'inventory') return;
	const accountId = event.event.value.accountId;
	if (!owned.has(accountId) || pending.has(accountId)) return;
	pending.set(
		accountId,
		setTimeout(() => {
			pending.delete(accountId);
			void refreshOwnedPurchases(accountId);
		}, 5000)
	);
});
