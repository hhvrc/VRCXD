import { expect, test } from './fixtures';
import type { Locator } from '@playwright/test';

// The rows that scroll sideways (helpers/horizontal-scroll.ts): Explore Instances' shelf tabs
// (upstream 355fd3c2) and the game log's session filters (upstream abf9e821). The mouse wheel moves
// a row that overflows left and right, the side with more beyond it fades, and the shelf row has
// chevrons only while it overflows. The E2E host lists fourteen shelves, more than fit at 1280px.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const scrollLeft = (row: Locator) => row.evaluate((node) => node.scrollLeft);
const mask = (row: Locator) => row.evaluate((node) => node.style.maskImage);

test('the explore shelves scroll sideways with the wheel and the chevrons, which show only on overflow', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 720 });
	await page.goto('/explore-instances');
	const main = page.getByRole('main');
	const row = main.getByRole('group').filter({ has: page.getByRole('button', { name: 'E2E Shelf 0 With A Long Title' }) });
	const left = main.getByRole('button', { name: 'Scroll tabs left' });
	const right = main.getByRole('button', { name: 'Scroll tabs right' });
	await expect(row.getByRole('button')).toHaveCount(14);

	await expect(right).toBeEnabled();
	await expect(left).toBeDisabled();
	expect(await mask(row)).toContain('linear-gradient');

	// A turn of the wheel over the row moves it sideways, not the page.
	await row.hover();
	await page.mouse.wheel(0, 200);
	await expect.poll(() => scrollLeft(row)).toBeGreaterThan(0);
	await expect(left).toBeEnabled();

	const before = await scrollLeft(row);
	await right.click();
	await expect.poll(() => scrollLeft(row)).toBeGreaterThan(before);

	// Wide enough for every shelf: no chevrons, no fade, and the wheel leaves the row alone.
	await page.setViewportSize({ width: 6000, height: 720 });
	await expect(right).toHaveCount(0);
	await expect(left).toHaveCount(0);
	await expect.poll(() => mask(row)).toBe('');
	await row.hover();
	await page.mouse.wheel(0, 200);
	expect(await scrollLeft(row)).toBe(0);

	// Narrow again, the chevrons come back.
	await page.setViewportSize({ width: 1280, height: 720 });
	await expect(right).toBeEnabled();
});

test("the game log's session filters scroll sideways with the wheel when they overflow", async ({ page }) => {
	await page.setViewportSize({ width: 1600, height: 720 });
	await page.goto('/game-log');
	const sessions = page.getByRole('main').getByRole('radio', { name: 'Sessions view' });
	await sessions.click();
	// The view switch leads the filter row.
	const row = sessions.locator('xpath=ancestor::div[contains(@class, "overflow-x-auto")][1]');
	await expect(row).toBeVisible();

	// The filters fit: nothing fades and the wheel does not move them.
	await expect.poll(() => mask(row)).toBe('');
	await row.hover();
	await page.mouse.wheel(0, 200);
	expect(await scrollLeft(row)).toBe(0);

	// Too narrow for them: the right side fades, the wheel moves the row and the left side fades too.
	await page.setViewportSize({ width: 900, height: 720 });
	await expect.poll(() => mask(row)).toContain('linear-gradient');
	await row.hover();
	await page.mouse.wheel(0, 200);
	await expect.poll(() => scrollLeft(row)).toBeGreaterThan(0);
	await expect.poll(() => mask(row)).toContain('transparent, black 2rem');
});
