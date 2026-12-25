import { expect, friends, test } from './fixtures';

// A copy the user asked for says whether it worked, through the one helper every copy button uses
// (copyOrSayFailed): "Copy failed" as a toast when the browser refuses, as the original's
// copyToClipboard does. The launch dialog said its own "Instance copied failed" instead.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

async function openLaunchDialog(page: import('@playwright/test').Page) {
	await page.goto('/friend-list');
	await page.locator('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await popup.getByRole('button', { name: 'Launch/Invite' }).first().click();
	const dialog = page.getByRole('dialog', { name: 'Launch' });
	await expect(dialog).toBeVisible();
	return dialog;
}

test("upstream #1191 the launch dialog's copy says it copied", async ({ page }) => {
	await page.addInitScript(() => {
		(window as unknown as { copiedText: string[] }).copiedText = [];
		navigator.clipboard.writeText = async (text: string) => void (window as unknown as { copiedText: string[] }).copiedText.push(text);
	});
	const dialog = await openLaunchDialog(page);
	await dialog.getByRole('button', { name: 'Copy to clipboard' }).last().click();
	// The fake VRChat has no short name for the instance, so the dialog shows that error over the
	// "copied" notice; what was copied and that no failure was said are what tell.
	await expect.poll(() => page.evaluate(() => (window as unknown as { copiedText: string[] }).copiedText)).toEqual(['wrld_e2e_lobby:1001~region(eu)']);
	await expect(page.getByText('Copy failed', { exact: true })).toHaveCount(0);
});

test("the launch dialog's copy says when the browser refused it", async ({ page }) => {
	await page.addInitScript(() => {
		navigator.clipboard.writeText = () => Promise.reject(new DOMException('Denied', 'NotAllowedError'));
	});
	const dialog = await openLaunchDialog(page);
	await dialog.getByRole('button', { name: 'Copy to clipboard' }).last().click();
	await expect(page.getByText('Copy failed', { exact: true })).toBeVisible();
	await expect(dialog.getByText('Instance copied failed')).toHaveCount(0);
	await expect(dialog.getByText('Instance copied to clipboard')).toHaveCount(0);
});
