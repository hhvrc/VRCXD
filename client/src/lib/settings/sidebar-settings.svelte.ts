import { m } from '#lib/paraglide/messages.js';
import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
import { Setting } from '#lib/settings/setting.svelte.js';

// The original appearance store's sidebar options, under the same storage names.
export const SORT_OPTIONS = [
	{ value: 'Sort Alphabetically', get label() { return m.view_settings_appearance_side_panel_sorting_alphabetical(); } },
	{ value: 'Sort by Status', get label() { return m.view_settings_appearance_side_panel_sorting_status(); } },
	{ value: 'Sort Private to Bottom', get label() { return m.view_settings_appearance_side_panel_sorting_private_to_bottom(); } },
	{ value: 'Sort by Last Active', get label() { return m.view_settings_appearance_side_panel_sorting_last_active(); } },
	{ value: 'Sort by Last Seen', get label() { return m.view_settings_appearance_side_panel_sorting_last_seen(); } },
	{ value: 'Sort by Time in Instance', get label() { return m.view_settings_appearance_side_panel_sorting_time_in_instance(); } },
	{ value: 'Sort by Location', get label() { return m.view_settings_appearance_side_panel_sorting_location(); } }
] as const;

const DEFAULT_SORT = ['Sort Private to Bottom', 'Sort by Time in Instance', 'Sort by Last Active'];

/** Earlier port builds stored a VRChat group by its bare name; the original keys it friend:group_N. */
function withGroupKeys(keys: string[]): string[] {
	return keys.map((key) => (key.includes(':') ? key : `friend:${key}`));
}

class SidebarSettings {
	groupByInstance = new Setting('VRCX_sidebarGroupByInstance', true);
	hideSameInstance = new Setting('VRCX_hideFriendsInSameInstance', false);
	sameInstanceAboveFavorites = new Setting('VRCX_sameInstanceAboveFavorites', false);
	divideByFriendGroup = new Setting('VRCX_sidebarDivideByFriendGroup', true);
	cosmetics = new Setting('VRCX_sidebarCosmetics', false);
	sortMethods = $state<string[]>(readSetting<string[]>('VRCX_sidebarSortMethods', DEFAULT_SORT));
	favoriteGroups = $state<string[]>([]);
	favoriteGroupOrder = $state<string[]>([]);
	private owner = '';

	start(owner: string) {
		this.owner = owner;
		this.favoriteGroups = this.readGroups('VRCX_sidebarFavoriteGroups');
		this.favoriteGroupOrder = this.readGroups('VRCX_sidebarFavoriteGroupOrder');
	}

	private readGroups(key: string): string[] {
		if (!this.owner) return [];
		const scoped = key + ':' + this.owner;
		let groups = readSetting<unknown>(scoped, null);
		// Older builds shared the selection. Keep it for the first account that opens this browser.
		if (groups === null && !readSetting(key + ':migrated', false)) {
			groups = readSetting<unknown>(key, []);
			storeSetting(scoped, groups);
			storeSetting(key + ':migrated', true);
		}
		return Array.isArray(groups) ? withGroupKeys(groups.filter((key) => typeof key === 'string')) : [];
	}

	/** The original's handleSaveSidebarSortOrder: no repeats, and no gaps before a later choice. */
	setSort(index: 0 | 1 | 2, method: string) {
		const order = [...this.sortMethods, '', '', ''].slice(0, 3);
		order[index] = method;
		if (order[0] === order[1]) order[1] = '';
		if (order[0] === order[2]) order[2] = '';
		if (order[1] === order[2]) order[2] = '';
		if (!order[0]) order[1] = '';
		if (!order[1]) order[2] = '';
		this.sortMethods = order;
		storeSetting('VRCX_sidebarSortMethods', order);
	}

	/** An empty list means every group, as in the original's sidebarSettingsUtils. */
	setFavoriteGroups(value: string[], allKeys: string[]) {
		const next = !value.length || (value.length >= allKeys.length && allKeys.every((k) => value.includes(k))) ? [] : value;
		this.favoriteGroups = next;
		if (this.owner) storeSetting('VRCX_sidebarFavoriteGroups:' + this.owner, next);
	}

	setFavoriteGroupOrder(value: string[]) {
		this.favoriteGroupOrder = value;
		if (this.owner) storeSetting('VRCX_sidebarFavoriteGroupOrder:' + this.owner, value);
	}
}

export const sidebarSettings = new SidebarSettings();
