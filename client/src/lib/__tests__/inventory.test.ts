import { describe, expect, it } from 'vitest';
import {
	canDeleteImage,
	cosmeticFromMetadata,
	cosmeticOfKind,
	inventoryTypeOptions,
	isNewItem,
	listingCosmetics,
	previewCosmetics,
	shownImages,
	ugcCount,
	type InventoryImage,
	type InventoryItem
} from '#lib/content/inventory.js';
import type { Cosmetic } from '#lib/settings/cosmetics.svelte.js';

const image = (id: string, isUgc: boolean, fileId: string | null = `file_${id}`): InventoryImage => ({
	id,
	fileId,
	name: id,
	imageUrl: `https://img/${id}`,
	frames: null,
	framesOverTime: null,
	loopStyle: null,
	animationStyle: null,
	isUgc,
	created_at: null
});

const item = (id: string, itemType: string, extra: Partial<InventoryItem> = {}): InventoryItem => ({
	id,
	name: id,
	description: null,
	imageUrl: null,
	itemType,
	itemTypeLabel: null,
	created_at: null,
	...extra
});

// Upstream 71e5dce7: the Inventory page's emoji and sticker lists, its tab and the cosmetic preview.
describe('emojis and stickers from the inventory', () => {
	it("shows VRChat's own only when asked, and counts only the user's against the limit", () => {
		const list = [image('mine', true), image('wave', false)];
		expect(shownImages(list, false).map((i) => i.id)).toEqual(['mine']);
		expect(shownImages(list, true).map((i) => i.id)).toEqual(['mine', 'wave']);
		expect(ugcCount(list)).toBe(1);
	});

	it("deletes only the user's own, by file id", () => {
		expect(canDeleteImage(image('mine', true))).toBe(true);
		expect(canDeleteImage(image('wave', false))).toBe(false);
		expect(canDeleteImage(image('lost', true, null))).toBe(false);
	});
});

describe('the Inventory tab', () => {
	it('marks unseen items New, never global ones', () => {
		expect(isNewItem(item('a', 'bundle', { isSeen: false }))).toBe(true);
		expect(isNewItem(item('b', 'bundle', { isSeen: true }))).toBe(false);
		expect(isNewItem(item('g', 'droneSkin', { isGlobal: true }))).toBe(false);
	});

	// Spawnable items read "prop", a word VRChat does not use.
	it("upstream #1363 names a type by VRChat's own label, Item and not prop", () => {
		expect(inventoryTypeOptions([item('a', 'prop', { itemTypeLabel: 'Item' })])).toEqual([{ value: 'prop', label: 'Item' }]);
	});

	it('offers each type once by its label, sorted, keeping types already seen', () => {
		const options = inventoryTypeOptions(
			[item('a', 'sticker', { itemTypeLabel: 'Sticker' }), item('b', 'bundle', { itemTypeLabel: 'Bundle' }), item('c', 'sticker', { itemTypeLabel: 'Other label' }), item('d', 'odd')],
			new Map([['iconFrame', 'Icon Frame']])
		);
		expect(options).toEqual([
			{ value: 'bundle', label: 'Bundle' },
			{ value: 'iconFrame', label: 'Icon Frame' },
			{ value: 'odd', label: 'odd' },
			{ value: 'sticker', label: 'Sticker' }
		]);
	});
});

describe('the cosmetic hover preview', () => {
	const frame: Cosmetic = { id: 'invt_frame', itemType: 'iconFrame', assets: [{ type: 'base', url: 'https://img/frame' }], productId: 'prod_frame', publishedListings: ['list_a'] };
	const plate: Cosmetic = { id: 'invt_plate', itemType: 'nameplateEffect', assets: [], gradientStart: 'ff0000', gradientEnd: '00ff00', productId: null, publishedListings: ['list_bundle'] };
	const bare: Cosmetic = { id: 'invt_bare', itemType: 'profileEffect', assets: [], productId: 'prod_frame' };
	const templates = new Map([frame, plate, bare].map((c) => [c.id, c]));

	it('reads a cosmetic item from its own metadata', () => {
		const shown = previewCosmetics(
			item('inv_1', 'nameplateEffect', { templateId: 'invt_x', metadata: { gradientStart: 'aa', gradientEnd: 'bb', assets: [{ type: 'mainAnimation', url: 'https://img/main', totalDurationMs: 900 }, { type: 'base', url: '' }] } }),
			(id) => templates.get(id)
		);
		expect(shown).toEqual([{ id: 'invt_x', itemType: 'nameplateEffect', gradientStart: 'aa', gradientEnd: 'bb', assets: [{ type: 'mainAnimation', url: 'https://img/main', totalDurationMs: 900 }] }]);
		expect(previewCosmetics(item('inv_2', 'iconFrame'), (id) => templates.get(id))).toEqual([]);
		expect(cosmeticFromMetadata('x', null, 'iconFrame')).toBeNull();
	});

	it("previews a bundle's cosmetics by their template ids, and nothing for other items", () => {
		const bundle = item('inv_b', 'bundle', { metadata: { inventoryItemsToInstantiate: ['invt_frame', 'invt_unknown', 'invt_plate'] } });
		expect(previewCosmetics(bundle, (id) => templates.get(id))).toEqual([frame, plate]);
		expect(previewCosmetics(item('inv_s', 'sticker', { metadata: { assets: [] } }), (id) => templates.get(id))).toEqual([]);
		expect(cosmeticOfKind([frame, plate], 'nameplateEffect')).toBe(plate);
		expect(cosmeticOfKind([frame], 'profileEffect')).toBeUndefined();
	});

	it('matches a store listing to what it sells by product and published listing', () => {
		expect(listingCosmetics({ id: 'list_a' }, templates.values())).toEqual([frame]);
		expect(listingCosmetics({ id: 'list_x', productIds: ['prod_frame'] }, templates.values())).toEqual([frame]);
		expect(listingCosmetics({ id: 'list_bundle', productIds: ['prod_frame'] }, templates.values())).toEqual([frame, plate]);
		expect(listingCosmetics({ id: 'list_none' }, templates.values())).toEqual([]);
	});
});
