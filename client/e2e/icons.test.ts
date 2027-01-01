import type { Page } from '@playwright/test';
import { expect, test } from './fixtures';

// The app draws its own icons with lucide and loads the Remix Icon font only for a stored or pasted
// name it has no drawing for (a custom dashboard's icon, say).
test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const remixRules = (page: Page) =>
	page.evaluate(() =>
		[...document.styleSheets].some((sheet) => {
			try {
				return [...sheet.cssRules].some((rule) => rule.cssText.includes('.ri-'));
			} catch {
				return false;
			}
		})
	);

test('the app\'s own icons are drawn without loading the icon font', async ({ page }) => {
	await page.goto('/');
	await expect(page.locator('svg[data-icon="ri-rss-line"]').first()).toBeAttached();
	await expect(page.locator('i[data-icon]')).toHaveCount(0);
	expect(await remixRules(page)).toBe(false);
});

test('a stored icon the app has no drawing for loads the font and shows from it', async ({ page }) => {
	await page.addInitScript(() =>
		localStorage.setItem('VRCX_dashboardConfigs', JSON.stringify({ dashboards: [{ id: 'e2e', name: 'E2E', icon: 'ri-ghost-line', rows: [] }] }))
	);
	await page.goto('/');
	const icon = page.locator('i[data-icon="ri-ghost-line"]').first();
	await expect(icon).toBeAttached();
	await expect.poll(() => remixRules(page)).toBe(true);
	await expect.poll(() => icon.evaluate((el) => getComputedStyle(el, '::before').content)).not.toBe('none');
});
