import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

// The System tab's "Use here". The host has one VRChat account, so the second one and its logins
// are answered here, as the server answers them.
const OTHER_ID = 'usr_e2e_other';

type Other = { sessionValid: boolean; hasSavedCredentials: boolean };

async function openAccounts(page: Page, other: Other) {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	const account = (userId: string, displayName: string, state: Other) => ({
		userId, displayName, username: userId + '-login', connected: state.sessionValid, loggedInAt: '2026-01-01T00:00:00Z', ...state
	});
	await page.route('**/1/accounts', (route) => route.fulfill({
		json: [account(ACCOUNT_ID, 'E2E Tester', { sessionValid: true, hasSavedCredentials: false }), account(OTHER_ID, 'E2E Other', other)]
	}));
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'System', exact: true }).click();
	await expect(row(page, 'E2E Tester')).toContainText('This browser');
}

const row = (page: Page, name: string) => page.locator('div.rounded-md.border').filter({ hasText: name }).filter({ hasText: 'Friends synced' });
const useHere = (page: Page) => page.getByRole('button', { name: 'Use here', exact: true }).click();
const owner = (page: Page) => page.evaluate(() => localStorage.getItem('vrcx.ownerUserId'));

test('Use here on an account with a live session switches to it without a login', async ({ page }) => {
	await openAccounts(page, { sessionValid: true, hasSavedCredentials: false });
	await useHere(page);
	await expect(row(page, 'E2E Other')).toContainText('This browser');
	await expect(page.locator('#vrchat-username')).toHaveCount(0);
	expect(await owner(page)).toBe(OTHER_ID);
});

test('Use here on a logged out account logs in with its saved password, through two-factor', async ({ page }) => {
	const other = { sessionValid: false, hasSavedCredentials: true };
	await openAccounts(page, other);
	await page.route(`**/1/accounts/${OTHER_ID}/relogin`, (route) => route.fulfill({ json: { status: 'needsTwoFactor', pendingId: 'pending', methods: ['totp'] } }));
	await page.route('**/1/accounts/login/2fa', (route) => {
		other.sessionValid = true;
		return route.fulfill({ json: { status: 'loggedIn', userId: OTHER_ID } });
	});
	await useHere(page);
	await expect(page.locator('#vrchat-2fa-code')).toBeVisible();
	// Not switched before the login is through: a reload would go on as the account that works.
	expect(await owner(page)).toBe(ACCOUNT_ID);
	await page.locator('#vrchat-2fa-code').fill('123456');
	await page.getByRole('button', { name: 'Verify', exact: true }).click();
	await expect(row(page, 'E2E Other')).toContainText('This browser');
	await expect(row(page, 'E2E Other')).toContainText('Session OK');
	await expect(page.getByRole('dialog')).toHaveCount(0);
	expect(await owner(page)).toBe(OTHER_ID);
});

test('Use here on a logged out account without a saved password asks for it, and can be cancelled', async ({ page }) => {
	const other = { sessionValid: false, hasSavedCredentials: false };
	await openAccounts(page, other);
	await page.route('**/1/accounts/login', (route) => {
		expect(route.request().postDataJSON()).toMatchObject({ username: OTHER_ID + '-login', password: 'made-up' });
		other.sessionValid = true;
		return route.fulfill({ json: { status: 'loggedIn', userId: OTHER_ID } });
	});
	await useHere(page);
	await expect(page.locator('#vrchat-username')).toHaveValue(OTHER_ID + '-login');
	await page.getByRole('button', { name: 'Cancel', exact: true }).click();
	await expect(page.getByRole('dialog')).toHaveCount(0);
	await expect(row(page, 'E2E Tester')).toContainText('This browser');
	expect(await owner(page)).toBe(ACCOUNT_ID);

	await useHere(page);
	await page.locator('#vrchat-password').fill('made-up');
	await page.getByRole('button', { name: 'Log in', exact: true }).click();
	await expect(row(page, 'E2E Other')).toContainText('This browser');
	await expect(row(page, 'E2E Other')).toContainText('Session OK');
	expect(await owner(page)).toBe(OTHER_ID);
});

test('Use here logs in when the account lost its session after the list was read', async ({ page }) => {
	const other = { sessionValid: true, hasSavedCredentials: false };
	await openAccounts(page, other);
	other.sessionValid = false;
	await useHere(page);
	await expect(page.locator('#vrchat-username')).toHaveValue(OTHER_ID + '-login');
	expect(await owner(page)).toBe(ACCOUNT_ID);
});
