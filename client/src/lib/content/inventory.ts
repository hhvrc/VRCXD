// The original's Inventory page logic since upstream 71e5dce7 (stores/gallery.js,
// composables/useCosmeticPreview.js and Tools/composables/useStoreShelves.js), as plain functions.
import type { Cosmetic, CosmeticKind } from '#lib/settings/cosmetics.svelte.js';

type Json = Record<string, unknown>;

/** GET inventory: one item, with VRChat's metadata as it came. */
export type InventoryItem = {
	id: string;
	name: string | null;
	description: string | null;
	imageUrl: string | null;
	itemType: string | null;
	itemTypeLabel: string | null;
	templateId?: string | null;
	created_at: string | null;
	flags?: string[] | null;
	isSeen?: boolean | null;
	isArchived?: boolean | null;
	isGlobal?: boolean;
	metadata?: Json | null;
};

/** GET gallery/items/{emoji|sticker}: the original's toInventoryImageEntry. */
export type InventoryImage = {
	id: string;
	fileId: string | null;
	name: string | null;
	imageUrl: string;
	frames: number | null;
	framesOverTime: number | null;
	loopStyle: string | null;
	animationStyle: string | null;
	isUgc: boolean;
	created_at: string | null;
};

export const SHOW_VRC_EMOJIS_KEY = 'VRCX_showVrcEmojis';
export const SHOW_VRC_STICKERS_KEY = 'VRCX_showVrcStickers';

/** filteredEmojiTable and filteredStickerTable: VRChat's own are shown only when asked for. */
export const shownImages = (images: InventoryImage[], showVrc: boolean): InventoryImage[] => (showVrc ? images : images.filter((image) => image.isUgc));

/** ugcEmojiCount and ugcStickerCount: what counts against the upload limit. */
export const ugcCount = (images: InventoryImage[]): number => images.filter((image) => image.isUgc).length;

/** What the user can delete: their own upload, by the file its image lives in. */
export const canDeleteImage = (image: InventoryImage): boolean => image.isUgc && !!image.fileId;

/**
 * The Inventory tab's type filter: every type seen in the unfiltered list, by its label, sorted by
 * label. The original reads them from the full inventory it keeps; here the types already known are
 * kept, so choosing one type does not shrink the choice to that type.
 */
export function inventoryTypeOptions(items: InventoryItem[], known: Map<string, string> = new Map()): { value: string; label: string }[] {
	const labels = new Map(known);
	for (const item of items) {
		if (item.itemType && !labels.has(item.itemType)) labels.set(item.itemType, item.itemTypeLabel || item.itemType);
	}
	return Array.from(labels, ([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label));
}

/** The New badge: an item the user has not looked at yet. Global items can't be marked. */
export const isNewItem = (item: InventoryItem): boolean => !item.isSeen && !item.isGlobal;

const COSMETIC_TYPES = new Set<string>(['iconFrame', 'profileEffect', 'nameplateEffect']);

/** A cosmetic as the port draws it, from an inventory item's or template's metadata. */
export function cosmeticFromMetadata(id: string, metadata: Json | null | undefined, itemType: string): Cosmetic | null {
	if (!metadata) return null;
	const assets = Array.isArray(metadata.assets)
		? (metadata.assets as Json[])
				.filter((asset) => typeof asset?.type === 'string' && typeof asset.url === 'string' && asset.url)
				.map((asset) => ({ type: asset.type as string, url: asset.url as string, totalDurationMs: typeof asset.totalDurationMs === 'number' ? asset.totalDurationMs : undefined }))
		: [];
	return {
		id,
		assets,
		itemType,
		gradientStart: typeof metadata.gradientStart === 'string' ? metadata.gradientStart : undefined,
		gradientEnd: typeof metadata.gradientEnd === 'string' ? metadata.gradientEnd : undefined
	};
}

/**
 * useCosmeticPreview.getPreviewCosmetics: what a hover over an item previews on the user's own
 * profile card. A cosmetic shows itself; a bundle shows the cosmetics it would give, looked up by
 * template id.
 */
export function previewCosmetics(item: InventoryItem, template: (templateId: string) => Cosmetic | undefined): Cosmetic[] {
	const type = item.itemType ?? '';
	if (COSMETIC_TYPES.has(type)) {
		const cosmetic = cosmeticFromMetadata(item.templateId || item.id, item.metadata, type);
		return cosmetic ? [cosmetic] : [];
	}
	if (type === 'bundle') {
		const ids = item.metadata?.inventoryItemsToInstantiate;
		if (!Array.isArray(ids)) return [];
		return ids.map((id) => (typeof id === 'string' ? template(id) : undefined)).filter((c): c is Cosmetic => !!c);
	}
	return [];
}

/** The one cosmetic of a kind among those previewed (CosmeticPreviewCard's iconFrame, profileEffect, nameplateEffect). */
export const cosmeticOfKind = (cosmetics: Cosmetic[], kind: CosmeticKind): Cosmetic | undefined => cosmetics.find((c) => c.itemType === kind);

/**
 * useStoreShelves.getListingCosmetics: the cosmetics a store listing sells, matched through each
 * template's product id and the listings it is published in, by the listing's id and its products.
 */
export function listingCosmetics(listing: { id: string; productIds?: string[] | null }, templates: Iterable<Cosmetic>): Cosmetic[] {
	const wanted = new Set([listing.id, ...(listing.productIds ?? [])]);
	const found: Cosmetic[] = [];
	for (const template of templates) {
		if (!template.assets.length && !template.gradientStart) continue;
		const ids = [template.productId, ...(template.publishedListings ?? [])];
		if (ids.some((id) => id && wanted.has(id)) && !found.includes(template)) found.push(template);
	}
	return found;
}
