import { beforeEach, describe, expect, test, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));

const store = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => store.get(key) ?? null,
	setItem: (key: string, value: string) => void store.set(key, value),
	removeItem: (key: string) => void store.delete(key)
});

const { friendLocationSettings, instanceChartSettings, gameLogSettings, notificationFilterSetting, calendarFeaturedSetting, imageCropAutoResizeSetting, customEndpointSetting } = await import(
	'../settings/page-settings.svelte.js'
);
const { mutualGraphSettings } = await import('../activity/mutual-graph-settings.svelte.js');
const { LAYOUT_DEFAULTS } = await import('../activity/mutual-graph.js');

// The pages kept these options with readSetting and storeSetting of their own. They are Settings
// now, under the same keys and in the same stored form (JSON), and read a stored value as the pages
// did: each case is what is stored, what the page read from it and what a change writes.

beforeEach(() => store.clear());

describe('the page settings keep their keys and stored form', () => {
	test('Friends Locations', () => {
		let s = friendLocationSettings();
		expect([s.showSameInstance.value, s.worldsView.value, s.showCosmetics.value, s.cardScale.value, s.cardSpacing.value]).toEqual([false, false, true, 1, 1]);

		store.set('VRCX_FriendLocationShowSameInstance', 'true');
		store.set('VRCX_FriendLocationWorldsView', 'true');
		store.set('VRCX_FriendLocationShowCosmetics', 'false');
		// The page read the sizes with Number(), clamping the scale to 0.6 and falling back to 1.
		store.set('VRCX_FriendLocationCardScale', '"0.8"');
		store.set('VRCX_FriendLocationCardSpacing', '0.5');
		s = friendLocationSettings();
		expect([s.showSameInstance.value, s.worldsView.value, s.showCosmetics.value, s.cardScale.value, s.cardSpacing.value]).toEqual([true, true, false, 0.8, 0.5]);
		store.set('VRCX_FriendLocationCardScale', '0.2');
		store.set('VRCX_FriendLocationCardSpacing', '"x"');
		s = friendLocationSettings();
		expect([s.cardScale.value, s.cardSpacing.value]).toEqual([0.6, 1]);

		s.cardScale.value = 0.75;
		s.cardSpacing.value = 0.25;
		s.showSameInstance.value = false;
		expect([store.get('VRCX_FriendLocationCardScale'), store.get('VRCX_FriendLocationCardSpacing'), store.get('VRCX_FriendLocationShowSameInstance')]).toEqual(['0.75', '0.25', 'false']);
	});

	test('the Mutual Friends graph clamps to its sliders as the page did', () => {
		let s = mutualGraphSettings();
		expect([s.iterations.value, s.spacing.value, s.curvature.value, s.separation.value, s.excluded.value]).toEqual([
			LAYOUT_DEFAULTS.layoutIterations,
			LAYOUT_DEFAULTS.layoutSpacing,
			LAYOUT_DEFAULTS.edgeCurvature,
			LAYOUT_DEFAULTS.communitySeparation,
			[]
		]);

		store.set('VRCX_MutualGraphLayoutIterations', '99999');
		store.set('VRCX_MutualGraphLayoutSpacing', '1');
		store.set('VRCX_MutualGraphEdgeCurvature', '0.15');
		// The page's clamp took a value that is not a finite number as the minimum.
		store.set('VRCX_MutualGraphCommunitySeparation', '"2"');
		store.set('VRCX_MutualGraphExcludedFriends', '["usr_a"]');
		s = mutualGraphSettings();
		expect([s.iterations.value, s.spacing.value, s.curvature.value, s.separation.value, s.excluded.value]).toEqual([1500, 8, 0.15, 0, ['usr_a']]);

		s.iterations.value = 900;
		s.excluded.value = ['usr_a', 'usr_b'];
		expect([store.get('VRCX_MutualGraphLayoutIterations'), store.get('VRCX_MutualGraphExcludedFriends')]).toEqual(['900', '["usr_a","usr_b"]']);
	});

	// A status preset needs to restore both the dot and the message.
	test('upstream #252 social status presets keep each status and its text together', async () => {
		const { StatusPresets } = await import('../settings/account-settings.svelte.js');
		const { api } = await import('../api/client.js');
		const presets = new StatusPresets();
		const first = { status: 'join me', statusDescription: 'Available' };
		const second = { status: 'busy', statusDescription: 'Available' };
		store.set('VRCX_statusPresets', JSON.stringify([first, second]));
		const put = vi.spyOn(api, 'put').mockResolvedValueOnce({ outcome: 'ok', presets: [first] })
			.mockResolvedValueOnce({ outcome: 'exists', presets: [first] })
			.mockResolvedValueOnce({ outcome: 'ok', presets: [] });
		const stop = presets.start('usr_one');
		expect(presets.local).toEqual([first, second]);
		expect(put).not.toHaveBeenCalled();
		expect(await presets.change(first)).toBe('ok');
		expect(put).toHaveBeenCalledWith('/1/accounts/usr_one/settings/status-presets', { ...first, remove: false });
		expect(presets.list).toEqual([first]);
		expect(store.get('VRCX_statusPresets')).toBe(JSON.stringify([second]));
		expect(await presets.change(first)).toBe('exists');
		await presets.change(first, true);
		expect(presets.list).toEqual([]);
		stop();
		put.mockRestore();
	});

	test('a late status preset response cannot replace a save or cross accounts', async () => {
		const { StatusPresets } = await import('../settings/account-settings.svelte.js');
		const { api } = await import('../api/client.js');
		const presets = new StatusPresets();
		const preset = { status: 'busy', statusDescription: 'Away' };
		const get = vi.spyOn(api, 'get');
		const put = vi.spyOn(api, 'put').mockResolvedValue({ outcome: 'ok', presets: [preset] });
		const delayed = Promise.withResolvers<unknown>();
		get.mockReturnValueOnce(delayed.promise).mockResolvedValueOnce([preset]);
		const stop = presets.start('usr_one');
		const load = presets.refresh();
		await presets.change(preset);
		delayed.resolve([]);
		await load;
		expect(presets.list).toEqual([preset]);
		const reconnect = presets.refresh();
		stop();
		presets.start('usr_two');
		await reconnect;
		expect(presets.list).toEqual([]);
		get.mockRestore();
		put.mockRestore();
	});

	test('Instance Activity', () => {
		let s = instanceChartSettings();
		expect([s.barWidth.value, s.detail.value, s.solo.value, s.noFriend.value]).toEqual([25, true, true, true]);
		store.set('VRCX_InstanceActivityBarWidth', '40');
		store.set('VRCX_InstanceActivityDetailVisible', 'false');
		store.set('VRCX_InstanceActivitySoloInstanceVisible', 'false');
		store.set('VRCX_InstanceActivityNoFriendInstanceVisible', 'false');
		s = instanceChartSettings();
		expect([s.barWidth.value, s.detail.value, s.solo.value, s.noFriend.value]).toEqual([40, false, false, false]);
		s.barWidth.value = 12;
		s.noFriend.value = true;
		expect([store.get('VRCX_InstanceActivityBarWidth'), store.get('VRCX_InstanceActivityNoFriendInstanceVisible')]).toEqual(['12', 'true']);
	});

	test('the Game Log reads anything but "sessions" as the table', () => {
		let s = gameLogSettings();
		expect([s.view.value, s.filters.value, s.vip.value]).toEqual(['table', [], false]);
		store.set('VRCX_gameLogViewMode', '"sessions"');
		store.set('VRCX_gameLogTableFilters', '["Location","OnPlayerJoined"]');
		store.set('VRCX_gameLogTableVIPFilter', 'true');
		s = gameLogSettings();
		expect([s.view.value, s.filters.value, s.vip.value]).toEqual(['sessions', ['Location', 'OnPlayerJoined'], true]);
		store.set('VRCX_gameLogViewMode', '"grid"');
		expect(gameLogSettings().view.value).toBe('table');
		s.view.value = 'table';
		s.filters.value = ['Event'];
		expect([store.get('VRCX_gameLogViewMode'), store.get('VRCX_gameLogTableFilters')]).toEqual(['"table"', '["Event"]']);
	});

	test('the Notifications filter', () => {
		store.set('VRCX_notificationTableFilters', '["invite"]');
		const s = notificationFilterSetting();
		expect(s.value).toEqual(['invite']);
		s.value = [];
		expect(store.get('VRCX_notificationTableFilters')).toBe('[]');
	});

	test('the switches that were read as "=== true"', () => {
		const cases = [
			['vrcx.groupCalendarShowFeaturedEvents', calendarFeaturedSetting],
			['vrcx.imageCropAutoResize', imageCropAutoResizeSetting],
			['VRCX_enableCustomEndpoint', customEndpointSetting]
		] as const;
		for (const [key, make] of cases) {
			expect(make().value, key).toBe(false);
			store.set(key, '"true"');
			expect(make().value, key).toBe(false);
			store.set(key, 'true');
			const s = make();
			expect(s.value, key).toBe(true);
			s.value = false;
			expect(store.get(key), key).toBe('false');
		}
	});
});
