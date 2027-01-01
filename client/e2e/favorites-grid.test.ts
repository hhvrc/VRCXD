import { ACCOUNT_ID, expect, test } from './fixtures';

for (const [type, prefix] of [['avatar', 'avtr'], ['world', 'wrld'], ['friend', 'usr']]) {
	test(`upstream #1106 #1156 #1168 large ${type} favorites keep selections across virtual rows, resizing and search`, async ({ page }) => {
		await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
		const base = `/1/accounts/${ACCOUNT_ID}/favorites/local`;
		const groupName = 'Large Collection';
		const items = Array.from({ length: 600 }, (_, i) => ({ groupName, targetId: `${prefix}_grid_${i}`, targetName: `Favorite Item ${i}` }));
		await page.route((url) => url.pathname === `${base}/groups`, (route) => route.fulfill({ json: [{ name: groupName, count: items.length }] }));
		await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: items }));
		await page.setViewportSize({ width: 1600, height: 720 });
		await page.goto(`/favorite-${type}s`);
		const main = page.getByRole('main');
		await main.getByRole('button', { name: /Large Collection/ }).click();
		const grid = main.locator('[data-favorites-grid]');
		const first = grid.getByText('Favorite Item 0', { exact: true });
		const last = grid.getByText('Favorite Item 599', { exact: true });
		await expect(first).toBeInViewport();
		expect(await grid.getByText(/^Favorite Item /).count()).toBeLessThan(150);
		const edit = main.getByRole('switch', { name: 'Edit Mode' });
		await edit.click();
		await grid.getByRole('checkbox').first().click();
		const beforeResize = await grid.evaluate((el) => el.scrollHeight);
		await page.setViewportSize({ width: 1024, height: 720 });
		await expect.poll(() => grid.evaluate((el) => el.scrollHeight)).toBeGreaterThan(beforeResize);
		await grid.evaluate((el) => el.scrollTop = el.scrollHeight);
		await expect(last).toBeInViewport();
		await expect(first).toHaveCount(0);
		await grid.evaluate((el) => el.scrollTop = 0);
		await expect(grid.getByRole('checkbox').first()).toBeChecked();
		await edit.click();
		await main.getByPlaceholder('Search', { exact: true }).fill('Favorite Item 599');
		await expect(grid.getByText(/^Favorite Item /)).toHaveCount(1);
		await expect(last).toBeInViewport();
	});
}

test('Players sorts a large local world group without sending IDs or starting an automatic refresh', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	const base = `/1/accounts/${ACCOUNT_ID}/favorites`;
	const groupName = 'World collection';
	const items = Array.from({ length: 250 }, (_, i) => ({
		groupName, targetId: `wrld_00000000-0000-4000-8000-${String(i).padStart(12, '0')}`, targetName: `Local world ${i}`
	}));
	const queries: string[] = [];
	const refreshed: string[] = [];
	await page.route((url) => url.pathname === `${base}/local/groups`, (route) => route.fulfill({ json: [{ name: groupName, count: items.length }] }));
	await page.route((url) => url.pathname === `${base}/local`, (route) => route.fulfill({ json: items }));
	await page.route((url) => url.pathname === `${base}/world-occupants`, (route) => {
		queries.push(new URL(route.request().url()).search);
		return route.fulfill({ json: { [items[249].targetId]: 42 } });
	});
	await page.route((url) => url.pathname === `${base}/local/refresh`, (route) => {
		refreshed.push(new URL(route.request().url()).searchParams.get('targetId')!);
		return route.fulfill({ json: { available: true, occupants: 73 } });
	});
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await main.getByRole('button', { name: /World collection/ }).click();
	await main.getByRole('combobox').first().click();
	await page.getByRole('option', { name: 'Players' }).click();
	const first = main.locator('[data-favorites-grid]').getByText(/^Local world /).first();
	await expect(first).toHaveText('Local world 249');
	expect(queries).toEqual(['']);
	expect(refreshed).toEqual([]);
	await main.getByRole('button', { name: 'Refresh', exact: true }).click();
	await expect(first).toHaveText('Local world 0');
	await main.getByRole('button', { name: 'Cancel Refresh' }).click();
	expect(refreshed).toEqual([items[0].targetId]);
});

test('upstream #1165 edit, reload, search and clear private favorite tags', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	const base = `/1/accounts/${ACCOUNT_ID}/favorites/local`;
	const groupName = 'Tag collection';
	const items = ['Alpha', 'Beta'].map((targetName) => ({ groupName, targetId: `wrld_${targetName}`, targetName }));
	await page.route((url) => url.pathname === `${base}/groups`, (route) => route.fulfill({ json: [{ name: groupName, count: items.length }] }));
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: items }));
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await main.getByRole('button', { name: /Tag collection/ }).click();
	const grid = main.locator('[data-favorites-grid]');
	const edit = async (value: string) => {
		await grid.getByRole('button', { name: 'Manage', exact: true }).first().click();
		await page.getByRole('menuitem', { name: 'Edit tags' }).click();
		const dialog = page.getByRole('dialog', { name: /Edit tags/ });
		await dialog.getByRole('textbox').fill(value);
		await dialog.getByRole('button', { name: 'Save' }).click();
		await expect(dialog).toBeHidden();
	};
	const key = `vrcxd.favoriteTags.${ACCOUNT_ID}.world`;
	await page.evaluate((key) => localStorage.setItem(key, JSON.stringify({ wrld_not_edited: ['Private'] })), key);
	await edit('VR, Dance, dance');
	expect(await page.evaluate((key) => JSON.parse(localStorage.getItem(key)!), key)).toEqual({ wrld_not_edited: ['Private'] });
	await page.evaluate((key) => localStorage.removeItem(key), key);
	await expect(grid.getByText('#VR #Dance')).toBeVisible();
	await page.reload();
	await main.getByPlaceholder('Search', { exact: true }).fill('#vr');
	await expect(grid.getByText('#VR #Dance')).toBeVisible();
	await expect(grid.getByRole('button', { name: 'Manage', exact: true })).toHaveCount(1);
	await edit('');
	await expect(grid.getByText('#VR #Dance')).toHaveCount(0);
	await page.reload();
	await main.getByPlaceholder('Search', { exact: true }).fill('#vr');
	await expect(grid.getByRole('button', { name: 'Manage', exact: true })).toHaveCount(0);
});
