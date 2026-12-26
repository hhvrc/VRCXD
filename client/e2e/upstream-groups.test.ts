import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, friends, test } from './fixtures';

// Inviting to a group and asking to join one.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

// The owner used to be discoverable only by inspecting the group JSON.
test('upstream #478 the group header links to the owner profile', async ({ page }) => {
	await page.goto('/group?id=grp_e2e_mine');
	const owner = page.locator(`main a[href="/user?id=${ACCOUNT_ID}"]`).first();
	await expect(owner).toBeVisible();
	await owner.click();
	await expect(page.getByRole('dialog', { name: 'User details' }).getByRole('button', { name: 'E2E Tester' }).first()).toBeVisible();
});

/** The account may invite to its own group; the shared fake account is not listed as a member of it. */
const mayInvite = (page: Page) =>
	page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/instances/options$`), (route) =>
		route.fulfill({ json: { displayName: 'E2E Tester', isSupporter: false, ageVerified: false, currentLocation: null, groups: [{ id: 'grp_e2e_mine', name: 'E2E Own Group', permissions: ['group-invites-manage'] }] } })
	);

// The list of groups opened behind the user's pop-up, where nothing could be picked.
test("upstream #1429 a group is picked in Invite To Group over the user's pop-up", async ({ page }) => {
	await mayInvite(page);
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	await page.getByRole('dialog', { name: 'User details' }).getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Invite To Group' }).click();

	const dialog = page.getByRole('dialog', { name: 'Invite To Group' });
	const groups = dialog.locator('[data-slot="popover-trigger"]').first();
	// A click fails on anything covered, so these say the list is on top.
	await groups.click();
	await page.locator('[data-slot="popover-content"]').getByRole('button', { name: 'E2E Own Group' }).click();
	await expect(groups).toHaveText('E2E Own Group');
	await expect(dialog.getByRole('button', { name: 'Invite', exact: true })).toBeEnabled();
});

// The group's Invite To Group offered an empty list of friends.
test("upstream #1263 Invite To Group from a group's page lists the friends", async ({ page }) => {
	await mayInvite(page);
	await page.goto('/group?id=grp_e2e_mine');
	await page.getByRole('main').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Invite To Group' }).click();

	const dialog = page.getByRole('dialog', { name: 'Invite To Group' });
	await dialog.locator('[data-slot="popover-trigger"]').nth(1).click();
	const list = page.locator('[data-slot="popover-content"]');
	for (const friend of Object.values(friends)) await expect(list.getByRole('button', { name: friend.name })).toBeVisible();
});

// Asking to join a group emptied its name and description off the page.
test('upstream #1266 asking to join a group keeps its name and description', async ({ page }) => {
	await page.goto('/group?id=grp_e2e_ask');
	const main = page.getByRole('main');
	await expect(main.getByText('E2E ask to join', { exact: true })).toBeVisible();
	const reread = page.waitForResponse(/\/groups\/grp_e2e_ask\/details$/);
	await main.getByRole('button', { name: /request/i }).click();
	await expect(page.getByText(/request sent/i)).toBeVisible();
	await reread;

	await expect(main.getByText('E2E Ask Group').first()).toBeVisible();
	await expect(main.getByText('E2E ask to join', { exact: true })).toBeVisible();
});
