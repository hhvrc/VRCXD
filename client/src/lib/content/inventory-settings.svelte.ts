import { Setting } from '#lib/settings/setting.svelte.js';
import { SHOW_VRC_EMOJIS_KEY, SHOW_VRC_STICKERS_KEY } from '#lib/content/inventory.js';

// The original's showVrcEmojis and showVrcStickers (upstream 71e5dce7): whether the emoji and
// sticker lists, and the boop dialog's emojis, show VRChat's own along with the user's. Per
// browser under the original's config keys; both off by default.
class InventorySettings {
	showVrcEmojis = new Setting(SHOW_VRC_EMOJIS_KEY, false, (value) => value === true || value === 'true');
	showVrcStickers = new Setting(SHOW_VRC_STICKERS_KEY, false, (value) => value === true || value === 'true');
}

export const inventorySettings = new InventorySettings();
