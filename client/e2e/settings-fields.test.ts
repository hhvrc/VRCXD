import { expect, test, waitForSidebar } from './fixtures';

// The settings' number field and colour picker (common/number-field.svelte and
// common/color-picker-button.svelte): each shows its value in a text box the user edits, and the
// box follows the value it is given, goes back to it on input it refuses, and keeps within bounds.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Interface' }).click();
});

test('the zoom field steps, keeps within its bounds and refuses what is not a number', async ({ page }) => {
	const zoom = page.getByRole('textbox', { name: 'Zoom' });
	await expect(zoom).toHaveValue('100');

	const field = zoom.locator('..');
	await field.getByRole('button', { name: 'Increase' }).click();
	await expect(zoom).toHaveValue('101');
	await field.getByRole('button', { name: 'Decrease' }).click();
	await expect(zoom).toHaveValue('100');

	await zoom.fill('9000');
	await zoom.press('Enter');
	await expect(zoom).toHaveValue('500');
	await zoom.fill('abc');
	await zoom.press('Enter');
	await expect(zoom).toHaveValue('500');
	await zoom.fill('100');
	await zoom.press('Enter');
	await expect(zoom).toHaveValue('100');
	expect(await page.evaluate(() => localStorage.getItem('VRCX_zoomLevel'))).toBe('100');
});

test('a trust colour takes a typed hex code, refuses a broken one and follows a preset', async ({ page }) => {
	const row = page.locator('div.flex.items-center.gap-3').filter({ has: page.locator('.x-tag-untrusted') });
	const trigger = row.getByRole('button').first();
	await expect(trigger).toContainText('#CCCCCC', { ignoreCase: true });

	await trigger.click();
	const hex = page.locator('input[type="color"] + input[maxlength="7"]');
	await expect(hex).toHaveValue('#cccccc');
	await hex.fill('#12ab34');
	await hex.press('Enter');
	await expect(trigger).toContainText('#12ab34', { ignoreCase: true });
	await expect(hex).toHaveValue('#12ab34');

	await hex.fill('nope');
	await hex.press('Enter');
	await expect(hex).toHaveValue('#12ab34');

	await page.getByRole('button', { name: '#CCCCCC' }).click();
	await expect(hex).toHaveValue('#cccccc');
	await expect(trigger).toContainText('#cccccc', { ignoreCase: true });
});
