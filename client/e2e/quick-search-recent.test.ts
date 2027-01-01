import { expect, friends, test } from './fixtures';
import type { Page } from '@playwright/test';

// Quick search's Recent list (upstream 340e2176): every pick goes to the top of it, once; each entry
// can be removed on its own without closing the search, and Clear history empties it.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

async function openSearch(page: Page) {
	await page.keyboard.press('Control+k');
	const dialog = page.getByRole('dialog', { name: 'Quick Search...' });
	await expect(dialog).toBeVisible();
	return dialog;
}

async function pick(page: Page, name: string) {
	const dialog = await openSearch(page);
	await dialog.getByRole('combobox').fill(name);
	await dialog.getByRole('option', { name }).click();
	// The pick opens the friend's pop-up; close it again. The pop-up can show the friend while the
	// search is still fading out, so it is found by its own name.
	const popup = page.getByRole('dialog', { name: 'User details' }).filter({ hasText: name });
	await expect(popup).toBeVisible();
	await page.keyboard.press('Escape');
	await expect(popup).toBeHidden();
}

test('quick search keeps recent picks newest first, removes one and clears them', async ({ page }) => {
	await page.goto('/friend-list');
	await expect(page.getByRole('main').getByText(friends.alice.name)).toBeVisible();

	let dialog = await openSearch(page);
	await expect(dialog.getByText('Recent', { exact: true })).toHaveCount(0);
	await page.keyboard.press('Escape');

	await pick(page, friends.alice.name);
	await pick(page, friends.bob.name);
	await pick(page, friends.alice.name);

	dialog = await openSearch(page);
	await expect(dialog.getByText('Recent', { exact: true })).toBeVisible();
	const recent = dialog.getByRole('option').filter({ has: page.getByRole('button', { name: 'Remove' }) });
	await expect(recent).toHaveText([friends.alice.name, friends.bob.name]);

	// Removing one leaves the search open on the rest.
	await recent.filter({ hasText: friends.bob.name }).getByRole('button', { name: 'Remove' }).click();
	await expect(dialog).toBeVisible();
	await expect(recent).toHaveText([friends.alice.name]);

	await dialog.getByRole('option', { name: 'Clear history' }).click();
	await expect(recent).toHaveCount(0);
	await expect(dialog.getByText('Recent', { exact: true })).toHaveCount(0);
});
