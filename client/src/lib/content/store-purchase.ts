export type StorePurchase = { listingId?: string; buyerId?: string; purchaseActive?: boolean; products?: { id: string }[] };

export function listingIsOwned(listing: { id: string; productIds?: string[] | null }, purchases: StorePurchase[], buyerId: string): boolean {
	const active = purchases.filter((purchase) => purchase.purchaseActive && purchase.buyerId === buyerId);
	if (active.some((purchase) => purchase.listingId === listing.id)) return true;
	const productIds = listing.productIds ?? [];
	return productIds.length > 0 && productIds.every((id) => active.some((purchase) => purchase.products?.some((product) => product.id === id)));
}

export function listingCanBePurchased(priceTokens: number | undefined, credits: number | null): boolean {
	return credits !== null && credits >= (priceTokens ?? 0);
}

/** How long a read of the purchases is kept: the original reads them again once an hour. */
export const OWNED_PURCHASES_MAX_AGE_MS = 3600_000;

/** Whether the purchases have to be read: never read, or read over an hour ago. */
export function ownedPurchasesAreStale(fetchedAt: number | undefined, now: number): boolean {
	return fetchedAt === undefined || now - fetchedAt >= OWNED_PURCHASES_MAX_AGE_MS;
}
