import { ACCOUNT_ID, expect, test } from './fixtures';

// My Avatars' grid takes its column count from its width, as the original's useAvatarCardGrid. The
// width was watched only when the grid was there as the page opened, so after starting in the table
// and switching to the grid, the columns no longer followed the window.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	// Twelve avatars, so the grid has enough cards to fill a row at any width.
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/avatars(\\?.*)?$`), async (route) => {
		const response = await route.fetch();
		const [mine] = await response.json();
		const many = Array.from({ length: 12 }, (_, i) => ({ ...mine, avatar: { ...mine.avatar, id: `avtr_e2e_grid_${i}`, name: `Grid Avatar ${i}` } }));
		await route.fulfill({ response, json: many });
	});
});

const columns = (page: import('@playwright/test').Page) =>
	page.locator('div.grid.p-1').evaluate((el) => getComputedStyle(el).gridTemplateColumns.split(' ').length);

for (const start of ['grid', 'table'] as const) {
	test(`the grid's columns follow the window after opening in the ${start} view`, async ({ page }) => {
		await page.addInitScript((view) => localStorage.setItem('VRCX_MyAvatarsViewMode', JSON.stringify(view)), start);
		await page.setViewportSize({ width: 1600, height: 900 });
		await page.goto('/my-avatars');
		if (start === 'table') {
			await expect(page.getByRole('row').filter({ hasText: 'Grid Avatar 0' })).toBeVisible();
			await page.getByRole('radio', { name: 'Grid view' }).click();
		}
		await expect(page.getByText('Grid Avatar 0')).toBeVisible();
		await expect.poll(() => columns(page)).toBeGreaterThan(2);
		const wide = await columns(page);

		await page.setViewportSize({ width: 800, height: 900 });
		await expect.poll(() => columns(page)).toBeLessThan(wide);
	});
}
