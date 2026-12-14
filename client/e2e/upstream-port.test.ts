import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test } from './fixtures';

// Changes ported from upstream that only show in a browser.

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** The own-profile answer as VRChat would give it for a verified account, changed by a save. */
async function verified(page: Page, ageVerified: boolean) {
	const saves: unknown[] = [];
	let status = '18+';
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/me(/options)?(\\?.*)?$`), async (route) => {
		const request = route.request();
		if (request.method() === 'PUT') {
			saves.push(request.postDataJSON());
			status = request.postDataJSON().ageVerificationStatus;
		}
		const response = await route.fetch(request.method() === 'PUT' ? { method: 'GET', url: request.url().replace('/options', ''), postData: '' } : {});
		await route.fulfill({ response, json: { ...(await response.json()), ageVerified, ageVerificationStatus: status } });
	});
	return saves;
}

const ownProfile = (page: Page) => page.getByRole('main');

test('a verified account chooses whether its age verification is shown', async ({ page }) => {
	const saves = await verified(page, true);
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	const toggle = ownProfile(page).getByRole('button', { name: /Display Age Verification/ });

	await expect(toggle).toContainText('Enabled');
	await toggle.click();
	await page.getByRole('dialog', { name: 'Confirm' }).getByRole('button', { name: /confirm/i }).click();
	await expect(toggle).toContainText('Disabled');
	expect(saves).toEqual([{ ageVerificationStatus: 'hidden' }]);
});

test('an account VRChat has not verified has no age verification to show', async ({ page }) => {
	await verified(page, false);
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	await expect(ownProfile(page).getByRole('button', { name: /Avatar Cloning/ })).toBeVisible();
	await expect(ownProfile(page).getByRole('button', { name: /Display Age Verification/ })).toHaveCount(0);
});

test('the nav has the original entry height and collapsed width', async ({ page }) => {
	await page.goto('/feed');
	const nav = page.locator('a[data-sidebar="menu-button"][href="/feed"]');
	await expect(nav).toBeVisible();
	await expect.poll(async () => (await nav.boundingBox())?.height).toBe(36);
	await page.locator('[data-slot="sidebar-trigger"]').click();
	await expect.poll(async () => (await nav.boundingBox())?.width).toBe(36);
	await expect.poll(async () => (await page.locator('[data-slot="sidebar-container"]').boundingBox())?.width).toBe(44);
});

test('the notification alarm has its own group, between desktop notifications and text to speech', async ({ page }) => {
	await page.goto('/settings');
	await page.getByRole('tab', { name: 'Notifications' }).click();
	const headings = page.getByRole('main').getByRole('heading');
	await expect(headings.filter({ hasText: 'Text-To-Speech' })).toBeVisible();
	const texts = (await headings.allInnerTexts()).map((text) => text.trim());
	const alarm = texts.indexOf('Notification Alarm');
	expect(alarm).toBeGreaterThan(texts.indexOf('Desktop Notifications'));
	expect(alarm).toBeLessThan(texts.indexOf('Text-To-Speech'));
});
