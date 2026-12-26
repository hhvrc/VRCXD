import { expect, friends, test, waitForSidebar } from './fixtures';

// Upstream items found testable while rechecking the ledger's exclusions, and an open issue
// (docs/prepush-coverage.md).
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

// The instances filled the pop-up and pushed the world's numbers and its ID behind buttons.
test('upstream #1889 a world has its instances in a tab, with its numbers and ID always beside them', async ({ page }) => {
	await page.route(/\/worlds\/wrld_e2e_lobby\/live$/, async (route) => {
		const response = await route.fetch();
		await route.fulfill({ response, json: { ...(await response.json()), instances: [['1001~region(eu)', 3], ['9999~region(eu)', 1]] } });
	});
	await page.goto('/world?id=wrld_e2e_lobby');
	const world = page.locator('[data-slot="world-details"]');
	const room = world.getByText(/^#9999\b/);
	const visits = world.getByText('Visits', { exact: true });
	const copyId = world.getByRole('button', { name: 'Copy ID' });
	await expect(room).toBeVisible();
	await expect(visits).toBeVisible();
	await expect(copyId).toBeVisible();

	await world.getByRole('tab', { name: 'JSON' }).click();
	await expect(world.getByRole('tabpanel', { name: 'JSON' })).toBeVisible();
	await expect(room).toBeHidden();
	await expect(visits).toBeVisible();
	await expect(copyId).toBeVisible();

	await world.getByRole('tab', { name: 'Instances' }).click();
	await expect(room).toBeVisible();
});

// The mouse stayed an arrow over the entries of the sidebars.
test('upstream #1608 the entries of both sidebars show the pointer cursor', async ({ page }) => {
	await page.goto('/feed');
	await waitForSidebar(page);
	await expect(page.locator('a[data-sidebar="menu-button"][href="/feed"]')).toHaveCSS('cursor', 'pointer');
	await expect(page.locator('button[data-sidebar="menu-button"]').first()).toHaveCSS('cursor', 'pointer');
	await expect(page.locator('.friend-row').first()).toHaveCSS('cursor', 'pointer');
});

// With a long memo the dialog ran past the bottom of the window, and its buttons with it.
test('upstream #1652 the note and memo dialog keeps its buttons on the screen', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 600 });
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog', { name: 'User details' }).filter({ hasText: friends.alice.name });
	await popup.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Edit Note and Memo' }).click();
	const dialog = page.getByRole('dialog', { name: 'Edit Note And Memo' });
	const fields = dialog.locator('textarea');
	await expect(fields).toHaveCount(2);
	await fields.nth(0).fill(Array.from({ length: 40 }, (_, i) => `n${i}`).join('\n'));
	await fields.nth(1).fill(Array.from({ length: 80 }, (_, i) => `memo line ${i}`).join('\n'));

	await expect(dialog.getByRole('button', { name: 'Confirm' })).toBeInViewport({ ratio: 1 });
	await expect.poll(() => dialog.evaluate((el) => el.getBoundingClientRect().bottom <= innerHeight)).toBe(true);
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();
});
