import { ACCOUNT_ID, expect, test } from './fixtures';

for (const [type, prefix] of [['avatar', 'avtr'], ['world', 'wrld'], ['friend', 'usr']]) {
	test(`large ${type} favorites keep selections across virtual rows, resizing and search`, async ({ page }) => {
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
