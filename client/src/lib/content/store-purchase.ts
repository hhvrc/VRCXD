import { toast } from 'svelte-sonner';
import { api } from '#lib/api/client.js';
import { vrchatFileUrl } from '#lib/api/links.js';
import type { Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
import { commaNumber } from '#lib/helpers/format.js';
import { m } from '#lib/paraglide/messages.js';

export type StorePurchase = { listingId?: string; buyerId?: string; purchaseActive?: boolean; products?: { id: string }[] };

type OwnableListing = { id: string; productIds?: string[] | null };

/**
 * The original's isListingOwned, from the account's active purchases: a purchase of the listing
 * itself, or purchases that cover every one of its products.
 */
export function ownership(purchases: StorePurchase[], buyerId: string): (listing: OwnableListing) => boolean {
	const active = purchases.filter((purchase) => purchase.purchaseActive && purchase.buyerId === buyerId);
	const listings = new Set(active.map((purchase) => purchase.listingId).filter((id): id is string => !!id));
	const products = new Set(active.flatMap((purchase) => (purchase.products ?? []).map((product) => product.id)));
	return (listing) => {
		if (listings.has(listing.id)) return true;
		const ids = listing.productIds ?? [];
		return ids.length > 0 && ids.every((id) => products.has(id));
	};
}

export function listingIsOwned(listing: OwnableListing, purchases: StorePurchase[], buyerId: string): boolean {
	return ownership(purchases, buyerId)(listing);
}

export function listingCanBePurchased(priceTokens: number | undefined, credits: number | null): boolean {
	return credits !== null && credits >= (priceTokens ?? 0);
}

/** A listing's picture: its own URL, or the file its imageId names. */
export function listingImageUrl(listing: { imageUrl?: string | null; imageId?: string | null }): string {
	if (listing.imageUrl) return listing.imageUrl;
	if (listing.imageId) return vrchatFileUrl(listing.imageId);
	return '';
}

/**
 * The confirm the original shows before buying one of a listing (AvatarDialog's, the world store
 * tab's and the VRChat Store tool's purchaseListing): on yes it closes, buys one at the price
 * asked and says so. The callers differ in how a failure is shown and what is read again after.
 */
export function purchaseConfirming(
	listing: { id: string; displayName?: string | null },
	totalPrice: number,
	how: { path: string; close: () => void; start?: () => void; onError: (err: unknown) => void; settle: () => Promise<unknown> | void }
): Confirming {
	return {
		description: m.dialog_avatar_info_purchase_confirm({ name: listing.displayName ?? '', price: commaNumber(totalPrice) }),
		run: async () => {
			how.close();
			how.start?.();
			try {
				await api.post(how.path, { listingId: listing.id, totalPrice, quantity: 1 });
				toast.success(m.dialog_avatar_info_purchase_success());
			} catch (err) {
				how.onError(err);
			} finally {
				await how.settle();
			}
		}
	};
}

/** How long a read of the purchases is kept: the original reads them again once an hour. */
export const OWNED_PURCHASES_MAX_AGE_MS = 3600_000;

/** Whether the purchases have to be read: never read, or read over an hour ago. */
export function ownedPurchasesAreStale(fetchedAt: number | undefined, now: number): boolean {
	return fetchedAt === undefined || now - fetchedAt >= OWNED_PURCHASES_MAX_AGE_MS;
}
