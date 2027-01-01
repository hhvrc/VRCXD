import { expect, test } from './fixtures';

// The System theme (the default) follows the system's light or dark preference, also when it
// changes while the page is open.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

// Opening the app on a light system should still honour a saved dark theme.
test('upstream #6 dark mode overrides a light system preference', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_ThemeMode', JSON.stringify('dark')));
	await page.emulateMedia({ colorScheme: 'light' });
	await page.goto('/friend-list');
	await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
	await expect(page.locator('html')).toHaveClass(/\bdark\b/);
});

test('upstream #216 #1928 the System theme follows the system preference as it changes', async ({ page }) => {
	await page.emulateMedia({ colorScheme: 'dark' });
	await page.goto('/friend-list');
	const root = page.locator('html');
	await expect(root).toHaveAttribute('data-theme', 'dark');
	await expect(root).toHaveClass(/\bdark\b/);

	await page.emulateMedia({ colorScheme: 'light' });
	await expect(root).toHaveAttribute('data-theme', 'light');
	await expect(root).not.toHaveClass(/\bdark\b/);

	await page.emulateMedia({ colorScheme: 'dark' });
	await expect(root).toHaveAttribute('data-theme', 'dark');
});
