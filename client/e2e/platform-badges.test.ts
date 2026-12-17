import type { Locator, Page } from '@playwright/test';
import { ACCOUNT_ID, expect, friends, test } from './fixtures';

// The platform badges (PlatformBadge): one per platform a world or avatar is built for, or the one a
// user is on, each with the platform's name as its title and its colour on the outline. The pages
// had six copies whose titles disagreed (a world's Android badge said "Quest", the avatar badges had
// none).
const ALL = ['standalonewindows', 'android', 'ios'];

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** The fake VRChat builds nothing for any platform; this answers as if built for all three. */
async function builtForAll(page: Page, path: RegExp, patch: (body: Record<string, unknown>) => void) {
	await page.route(path, async (route) => {
		const response = await route.fetch();
		const body = await response.json();
		for (const item of Array.isArray(body) ? body : [body]) if (item) patch(item);
		await route.fulfill({ response, json: body });
	});
}

async function expectColouredBadges(scope: Locator, titles: string[]) {
	for (const title of titles) {
		const badge = scope.locator(`[title="${title}"][data-platform]`).first();
		await expect(badge).toBeVisible();
		// The outline is the platform's colour, the same as its icon's, not the outline's grey.
		const [border, color] = await badge.evaluate((el) => [getComputedStyle(el).borderTopColor, getComputedStyle(el).color]);
		expect(border, title).toBe(color);
	}
}

test("a world's pop-up shows a coloured badge for each platform it is built for", async ({ page }) => {
	await builtForAll(page, /\/worlds\/wrld_e2e_lobby\/live$/, (world) => {
		world.unityPackages = ALL.map((platform) => ({ platform, variant: 'standard', unityVersion: '2022.3.22f1' }));
	});
	await page.goto('/world?id=wrld_e2e_lobby');
	await expectColouredBadges(page.getByRole('main'), ['PC', 'Android', 'iOS']);
});

test('an avatar shows its last impostor version without advertising an impostor-only platform', async ({ page }) => {
	const id = 'avtr_e2e_mine';
	await page.route(`**/1/accounts/${ACCOUNT_ID}/avatars/${id}/details`, (route) => route.fulfill({ json: {
		avatar: {
			id, name: 'Mixed builds', performance: { android: 'Good' },
			unityPackages: [
				{ platform: 'standalonewindows', variant: 'standard' },
				{ platform: 'android', variant: 'impostor', impostorizerVersion: '1' },
				{ platform: 'android', variant: 'impostor', impostorizerVersion: '2' },
				{ platform: 'ios', variant: 'security' }
			]
		}
	} }));
	await page.goto(`/avatar?id=${id}`);
	const details = page.locator('[data-slot="avatar-details"]');
	await expect(details.getByText('v2', { exact: true })).toBeVisible();
	await expectColouredBadges(details, ['PC', 'iOS']);
	await expect(details.locator('[data-platform="android"]')).toHaveCount(0);
});

test('My Avatars shows a coloured badge for each platform in its table', async ({ page }) => {
	await builtForAll(page, new RegExp(`/1/accounts/${ACCOUNT_ID}/avatars(\\?.*)?$`), (item) => {
		(item.avatar as Record<string, unknown>).platforms = ALL;
	});
	await page.goto('/my-avatars');
	await page.getByRole('radio', { name: 'Table view' }).click();
	const row = page.getByRole('row').filter({ hasText: 'E2E Avatar' });
	await expectColouredBadges(row, ['PC', 'Android', 'iOS']);
});

test("upstream #141 a user's pop-up names the platform they are on", async ({ page }) => {
	await page.goto('/friend-list');
	await page.locator('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await expectColouredBadges(popup, ['PC']);
	await expect(popup.locator('[data-platform="standalonewindows"]')).toHaveText('PC');
});
