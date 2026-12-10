import { Setting } from '#lib/settings/setting.svelte.js';

// The per-browser options of single pages and dialogs, under the storage names (mostly the
// original's) they always had. Each is a factory, so a page reads what is stored when it opens, as
// it did when it read the keys itself; each value is written back as it changes.

const isTrue = (value: unknown) => value === true;

/** The Friends Locations page (the original's FriendsLocations.vue options). */
export function friendLocationSettings() {
	return {
		showSameInstance: new Setting('VRCX_FriendLocationShowSameInstance', false),
		// The worlds view is VRCXD's own, kept beside the original's options under a name in their style.
		worldsView: new Setting('VRCX_FriendLocationWorldsView', false),
		showCosmetics: new Setting('VRCX_FriendLocationShowCosmetics', true),
		// Read with Number(), so a number or a numeric string stored by an older build reads the same.
		cardScale: new Setting<number>('VRCX_FriendLocationCardScale', 1, (value) => Math.max(0.6, Number(value) || 1)),
		cardSpacing: new Setting<number>('VRCX_FriendLocationCardSpacing', 1, (value) => Number(value) || 1)
	};
}

/** The Instance Activity chart's options (the original's InstanceActivity.vue). */
export function instanceChartSettings() {
	return {
		barWidth: new Setting('VRCX_InstanceActivityBarWidth', 25),
		detail: new Setting('VRCX_InstanceActivityDetailVisible', true),
		solo: new Setting('VRCX_InstanceActivitySoloInstanceVisible', true),
		noFriend: new Setting('VRCX_InstanceActivityNoFriendInstanceVisible', true)
	};
}

/** The Game Log page's view and filters (the original's GameLog.vue). */
export function gameLogSettings() {
	return {
		view: new Setting<'sessions' | 'table'>('VRCX_gameLogViewMode', 'table', (value) => (value === 'sessions' ? 'sessions' : 'table')),
		filters: new Setting<string[]>('VRCX_gameLogTableFilters', []),
		vip: new Setting('VRCX_gameLogTableVIPFilter', false)
	};
}

/** The Notifications page's type filter (the original's Notification.vue). */
export const notificationFilterSetting = () => new Setting<string[]>('VRCX_notificationTableFilters', []);

/** The group calendar's "featured events" switch. */
export const calendarFeaturedSetting = () => new Setting('vrcx.groupCalendarShowFeaturedEvents', false, isTrue);

/** The image crop dialog's "upload without cropping" choice. */
export const imageCropAutoResizeSetting = () => new Setting('vrcx.imageCropAutoResize', false, isTrue);

/** The login page's custom API endpoint switch (the original's VRCX_enableCustomEndpoint). */
export const customEndpointSetting = () => new Setting('VRCX_enableCustomEndpoint', false, isTrue);
