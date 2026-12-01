import { describe, expect, test } from 'vitest';
import { listingCanBePurchased, listingIsOwned } from '#lib/content/store-purchase.js';

describe('store purchase helpers', () => {
	test('recognizes an owned listing and its products', () => {
		const purchases = [
			{ listingId: 'listing', buyerId: 'usr_me', purchaseActive: true },
			{ buyerId: 'usr_me', purchaseActive: true, products: [{ id: 'product' }] }
		];

		expect(listingIsOwned({ id: 'listing' }, purchases, 'usr_me')).toBe(true);
		expect(listingIsOwned({ id: 'other', productIds: ['product'] }, purchases, 'usr_me')).toBe(true);
		expect(listingIsOwned({ id: 'other', productIds: ['product'] }, purchases, 'usr_other')).toBe(false);
	});

	test('requires a known sufficient balance', () => {
		expect(listingCanBePurchased(10, 10)).toBe(true);
		expect(listingCanBePurchased(10, 9)).toBe(false);
		expect(listingCanBePurchased(10, null)).toBe(false);
	});
});
