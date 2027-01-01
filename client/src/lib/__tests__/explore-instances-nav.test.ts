import { describe, expect, test } from 'vitest';
import { pageOptions, panelInfo, panelLoader } from '../components/dashboard/panels.js';
import { allNavItems, navTop } from '../nav/nav-items.js';
import { defaultNavLayout } from '../nav/nav-layout.js';

// Upstream 0ab47294: Explore Instances is a page in the nav, after the Player List as in the
// original's navDefinitions and default layout, and a page a dashboard panel can show.
describe('explore instances in the nav', () => {
	test('the nav item, with the original\'s icon and label, after the player list', () => {
		const keys = navTop.map((item) => item.key);
		expect(keys.indexOf('explore-instances')).toBe(keys.indexOf('player-list') + 1);
		expect(keys.indexOf('explore-instances')).toBe(keys.indexOf('search') - 1);
		const item = allNavItems.find((i) => i.key === 'explore-instances');
		expect(item).toMatchObject({ icon: 'ri-planet-line', label: 'Explore Instances' });
	});

	test('the default layout places it between the player list and search', () => {
		const keys = defaultNavLayout().map((entry) => (entry.type === 'item' ? entry.key : entry.id));
		expect(keys.slice(keys.indexOf('player-list'), keys.indexOf('search') + 1)).toEqual(['player-list', 'explore-instances', 'search']);
	});

	test('a dashboard panel can show it', () => {
		expect(pageOptions.map((option) => option.key)).toContain('explore-instances');
		expect(panelInfo('explore-instances')).toMatchObject({ icon: 'ri-planet-line', label: 'Explore Instances' });
		expect(panelLoader('explore-instances')).toBeTypeOf('function');
	});
});
