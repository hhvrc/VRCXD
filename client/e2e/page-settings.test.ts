import { expect, test } from './fixtures';

// Pages keep their options in this browser under the original's storage names
// (settings/page-settings.svelte.ts): a change is stored as it is made, in the same JSON as before,
// and the page opens with it the next time.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const stored = (page: import('@playwright/test').Page, key: string) => page.evaluate((k) => localStorage.getItem(k), key);

test('the Game Log keeps its view', async ({ page }) => {
	await page.goto('/game-log');
	await expect(page.getByRole('radio', { name: 'Table view' })).toHaveAttribute('aria-checked', 'true');
	await page.getByRole('radio', { name: 'Sessions view' }).click();
	expect(await stored(page, 'VRCX_gameLogViewMode')).toBe('"sessions"');

	await page.reload();
	await expect(page.getByRole('radio', { name: 'Sessions view' })).toHaveAttribute('aria-checked', 'true');
	await page.getByRole('radio', { name: 'Table view' }).click();
	expect(await stored(page, 'VRCX_gameLogViewMode')).toBe('"table"');
});

test('Friends Locations keeps "separate same instance friends" and offers its tab by it', async ({ page }) => {
	await page.goto('/friends-locations');
	const sameInstanceTab = page.getByRole('main').getByText('Same instance', { exact: true });
	await expect(sameInstanceTab).toHaveCount(0);

	await page.getByRole('main').getByRole('button', { name: 'Settings', exact: true }).first().click();
	await page.getByText('Separate Same Instance Friends').locator('..').getByRole('switch').click();
	await expect(sameInstanceTab).toBeVisible();
	expect(await stored(page, 'VRCX_FriendLocationShowSameInstance')).toBe('true');

	await page.reload();
	await expect(sameInstanceTab).toBeVisible();
});

test('Friends Locations reads a card scale an older build stored as a string', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_FriendLocationCardScale', '"0.8"'));
	await page.goto('/friends-locations');
	await page.getByRole('main').getByRole('button', { name: 'Settings', exact: true }).first().click();
	await expect(page.getByText('Scale', { exact: true }).locator('..').getByText('80%')).toBeVisible();
});
