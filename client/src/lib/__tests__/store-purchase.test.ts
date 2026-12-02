import { describe, expect, test, vi } from 'vitest';

const post = vi.hoisted(() => vi.fn());
const toast = vi.hoisted(() => ({ success: vi.fn() }));
vi.mock('#lib/api/client.js', () => ({ api: { post } }));
vi.mock('svelte-sonner', () => ({ toast }));

const { listingCanBePurchased, listingImageUrl, listingIsOwned, ownership, purchaseConfirming } = await import('#lib/content/store-purchase.js');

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

	test('a listing is owned only when every one of its products is', () => {
		const owns = ownership([{ buyerId: 'usr_me', purchaseActive: true, products: [{ id: 'a' }] }], 'usr_me');
		expect(owns({ id: 'listing', productIds: ['a', 'b'] })).toBe(false);
		expect(owns({ id: 'listing', productIds: [] })).toBe(false);
	});

	test('an inactive purchase owns nothing', () => {
		const owns = ownership([{ listingId: 'listing', buyerId: 'usr_me', purchaseActive: false }], 'usr_me');
		expect(owns({ id: 'listing' })).toBe(false);
	});

	test('requires a known sufficient balance', () => {
		expect(listingCanBePurchased(10, 10)).toBe(true);
		expect(listingCanBePurchased(10, 9)).toBe(false);
		expect(listingCanBePurchased(10, null)).toBe(false);
	});

	test("a listing's picture is its own URL, else the file its imageId names", () => {
		expect(listingImageUrl({ imageUrl: 'https://example.test/a.png', imageId: 'file_1' })).toBe('https://example.test/a.png');
		expect(listingImageUrl({ imageId: 'file_1' })).toBe('https://api.vrchat.cloud/api/1/file/file_1/1/');
		expect(listingImageUrl({})).toBe('');
	});
});

describe('purchase confirm', () => {
	test('on yes it closes, buys one at the price asked, says so and settles', async () => {
		post.mockReset().mockResolvedValue({});
		toast.success.mockReset();
		const steps: string[] = [];
		const confirming = purchaseConfirming({ id: 'prod_1', displayName: 'Hat' }, 1200, {
			path: '/purchase',
			close: () => steps.push('close'),
			start: () => steps.push('start'),
			onError: () => steps.push('error'),
			settle: () => void steps.push('settle')
		});
		expect(confirming.description).toContain('1,200');
		await confirming.run();
		expect(post).toHaveBeenCalledWith('/purchase', { listingId: 'prod_1', totalPrice: 1200, quantity: 1 });
		expect(toast.success).toHaveBeenCalledOnce();
		expect(steps).toEqual(['close', 'start', 'settle']);
	});

	test('a failed purchase goes to the caller and still settles', async () => {
		const failure = new Error('refused');
		post.mockReset().mockRejectedValue(failure);
		toast.success.mockReset();
		const onError = vi.fn();
		const settle = vi.fn();
		await purchaseConfirming({ id: 'prod_1' }, 0, { path: '/purchase', close: () => {}, onError, settle }).run();
		expect(onError).toHaveBeenCalledWith(failure);
		expect(settle).toHaveBeenCalledOnce();
		expect(toast.success).not.toHaveBeenCalled();
	});
});
