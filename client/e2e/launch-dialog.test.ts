import { ACCOUNT_ID, control, expect, friends, test } from './fixtures';

// The launch dialog with the account's PC connected, which is when it offers VR and desktop mode.
test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.route('**/instances/short-name*', (route) => route.fulfill({ json: { shortName: 'e2eshort' } }));
	await control('/desktop/connect');
});
test.afterEach(() => control('/desktop/disconnect'));

async function openLaunchDialog(page: import('@playwright/test').Page, launchInvite: string, title: string) {
	await page.goto('/friend-list');
	await page.locator('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await popup.getByRole('button', { name: launchInvite }).first().click();
	const dialog = page.getByRole('dialog', { name: title, exact: true });
	await expect(dialog).toBeVisible();
	return dialog;
}

test('upstream #1985 the button that switches back to VR stays inside the dialog in Russian', async ({ page }) => {
	await page.addInitScript(() => {
		localStorage.setItem('VRCX_appLanguage', '"ru"');
		localStorage.setItem('vrcx.launchAsDesktop', 'true');
	});
	const dialog = await openLaunchDialog(page, 'Запустить/Пригласить', 'Запустить');
	const launch = dialog.getByRole('button', { name: 'Запускать в Десктоп‑режиме (без VR)' });
	const menu = dialog.getByRole('button', { name: 'Запустить', exact: true });
	for (const width of [1280, 360]) {
		await page.setViewportSize({ width, height: 800 });
		await expect(menu).toBeVisible();
		const outer = (await dialog.boundingBox())!;
		for (const button of [launch, menu]) {
			const box = (await button.boundingBox())!;
			expect(box.x).toBeGreaterThanOrEqual(outer.x);
			expect(box.x + box.width).toBeLessThanOrEqual(outer.x + outer.width);
		}
	}
	await menu.click();
	await expect(page.getByRole('menuitem', { name: 'Запустить' })).toBeVisible();
});

test('upstream #1986 the profile set in the launch options goes with the launch', async ({ page }) => {
	const launches: unknown[] = [];
	await page.route(`**/1/accounts/${ACCOUNT_ID}/game/launch`, (route) => {
		launches.push(route.request().postDataJSON().profile);
		return route.fulfill({ status: 204 });
	});
	const dialog = await openLaunchDialog(page, 'Launch/Invite', 'Launch');
	await dialog.getByRole('button', { name: 'Launch options' }).click();
	const options = page.getByRole('dialog', { name: 'VRChat Launch Options' });
	const profile = options.getByLabel('VRChat Profile');
	await profile.fill('2');
	await profile.press('Tab');
	// Not a profile: the field goes back to the one kept.
	await profile.fill('-1');
	await profile.press('Tab');
	await expect(profile).toHaveValue('2');
	await options.getByRole('button', { name: 'Close' }).click();
	await dialog.getByRole('button', { name: 'Launch (VR)' }).click();
	await expect.poll(() => launches).toEqual([2]);
});
