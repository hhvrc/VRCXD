import { readFile } from 'node:fs/promises';
import { expect, friends, test } from './fixtures';

// Saving a file from the page (helpers/download.ts): a pop-up's JSON and the image viewer's
// Download, which the browser receives as downloads under the names the original gives them.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

async function openAlice(page: import('@playwright/test').Page) {
	await page.goto('/friend-list');
	await page.locator('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await expect(popup).toBeVisible();
	return popup;
}

test("a user's JSON downloads as <id>.json", async ({ page }) => {
	const popup = await openAlice(page);
	await popup.getByRole('tab', { name: 'JSON' }).click();
	const [download] = await Promise.all([page.waitForEvent('download'), popup.getByRole('button', { name: 'Download' }).first().click()]);
	expect(download.suggestedFilename()).toBe(`${friends.alice.id}.json`);
	const saved = JSON.parse(await readFile(await download.path(), 'utf8'));
	expect(saved.id).toBe(friends.alice.id);
});

test('upstream #57 #446 the image viewer copies a PNG and downloads it named after its file', async ({ page }) => {
	await page.addInitScript(() => {
		Object.defineProperty(navigator, 'clipboard', { value: {
			async write([item]: ClipboardItem[]) {
				const image = await item.getType('image/png');
				document.documentElement.dataset.copiedImage = image.type + ':' + image.size;
			}
		} });
	});
	// A 1x1 PNG in place of the picture the server's image proxy would fetch from VRChat.
	const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');
	await page.route(/\/1\/images\?/, (route) => route.fulfill({ status: 200, contentType: 'image/png', body: png }));
	const popup = await openAlice(page);
	const view = popup.getByRole('button', { name: 'View full image' }).first();
	await view.hover({ force: true });
	await view.click({ force: true });
	const viewer = page.getByRole('dialog', { name: 'Image' });
	await expect(viewer).toBeVisible();
	await viewer.getByRole('button', { name: 'Copy', exact: true }).click();
	await expect(page.locator('html')).toHaveAttribute('data-copied-image', /^image\/png:[1-9]\d*$/);
	const [download] = await Promise.all([page.waitForEvent('download'), viewer.getByRole('button', { name: 'Download' }).click()]);
	expect(download.suggestedFilename()).toMatch(/^file_[0-9A-Za-z-]+\.png$/);
	expect(await readFile(await download.path())).toEqual(png);
});
