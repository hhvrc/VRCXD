import { Setting } from '#lib/settings/setting.svelte.js';
import { FREE_STORE_ITEM_NOTIFICATIONS_KEY, INVENTORY_BUNDLE_NOTIFICATIONS_KEY } from '#lib/content/store-checks.js';

// The original's two notification settings for the bundle and free store item popups, per
// browser under its config keys. Both default to on.
class StoreCheckSettings {
	inventoryBundles = new Setting(INVENTORY_BUNDLE_NOTIFICATIONS_KEY, true);
	freeStoreItems = new Setting(FREE_STORE_ITEM_NOTIFICATIONS_KEY, true);
}

export const storeCheckSettings = new StoreCheckSettings();
