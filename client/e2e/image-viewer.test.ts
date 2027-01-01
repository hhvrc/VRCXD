import { expect, friends, test } from './fixtures';

// The full-size image viewer opens from inside other pop-ups (a user's, a group's or a world's
// banner), so it has to lie over them. Both were dialogs of one layer, and the pop-up's host comes
// later in the layout, so the viewer opened behind the pop-up it was asked from.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test("a user's banner opens full size in front of the user's pop-up", async ({ page }) => {
	// Hold the automatic status card until the viewer opens so it would take Escape first.
	let showIssue!: () => void;
	const issue = new Promise<void>((resolve) => (showIssue = resolve));
	await page.route('**/1/vrchat-status', async (route) => {
		await issue;
		await route.fulfill({ json: { status: 'Test outage', indicator: 'major', summary: '', hasIssue: true } });
	});
	await page.goto('/friend-list');
	await page.locator('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await expect(popup).toBeVisible();

	const view = popup.getByRole('button', { name: 'View full image' }).first();
	await view.hover({ force: true });
	await view.click({ force: true });

	const viewer = page.getByRole('dialog', { name: 'Image' });
	await expect(viewer).toBeVisible();
	// Playwright clicks only what is on top at that point: behind the pop-up this would time out.
	await viewer.getByRole('button', { name: 'Zoom in' }).click({ timeout: 5000 });
	showIssue();
	await expect(page.getByText('Test outage', { exact: true })).toBeVisible();
	await page.keyboard.press('Escape');
	await expect(viewer).toBeHidden();
	await expect(popup).toBeVisible();
});
