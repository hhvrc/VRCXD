import { ACCOUNT_ID, expect, test } from './fixtures';

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => {
		localStorage.setItem('VRCX_onboarding_welcome_seen', 'true');
		localStorage.setItem('VRCX_MyAvatarsViewMode', '"table"');
	});
});

test('avatar rows open details, while right click and More expose the same actions without opening details', async ({ page }) => {
	await page.goto('/my-avatars');
	const row = page.getByRole('row').filter({ hasText: 'E2E Avatar' });
	const name = row.getByRole('button', { name: /^E2E Avatar/ });
	const details = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Select Avatar' }) });
	// Another browser flow renames the shared avatar, keeping its original prefix.
	for (const open of [() => row.getByRole('cell').first().click(), () => name.press('Enter')]) {
		await open();
		await expect(details).toBeVisible();
		await page.keyboard.press('Escape');
		await expect(details).toBeHidden();
	}

	for (const open of [() => name.click({ button: 'right' }), () => row.getByRole('button', { name: 'More actions' }).click()]) {
		await open();
		const menu = page.getByRole('menu');
		await expect(menu.getByRole('menuitem', { name: 'View Details' })).toBeVisible();
		await expect(details).toBeHidden();
		for (const action of ['Change Content Tags', 'Change Styles and Author Tags', 'Change Image']) {
			await expect(menu.getByRole('menuitem', { name: action })).toBeEnabled();
		}
		await menu.getByRole('menuitem', { name: 'View Details' }).click();
		await expect(details).toHaveCount(1);
		await page.keyboard.press('Escape');
		await expect(details).toBeHidden();
	}
});

test('performance sorts each platform independently, including missing ratings, and restores the last sort', async ({ page }) => {
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/avatars(\\?.*)?$`), async (route) => {
		const response = await route.fetch();
		const [mine] = await response.json();
		const ratings = ['Good', 'Poor', null];
		const rows = ratings.map((rating, i) => ({
			...mine,
			avatar: {
				...mine.avatar, id: `avtr_rank_${i}`, name: `Rank ${i}`,
				performancePc: rating, performanceAndroid: ratings[(i + 1) % 3], performanceIos: ratings[(i + 2) % 3]
			}
		}));
		await route.fulfill({ response, json: rows });
	});
	await page.goto('/my-avatars');
	const names = page.getByRole('row').getByText(/^Rank [0-2]$/);
	await expect(names).toHaveCount(3);
	for (const [platform, order] of [['PC', [2, 0, 1]], ['Android', [1, 2, 0]], ['iOS', [0, 1, 2]]] as const) {
		const header = page.getByRole('button', { name: platform + ' Performance' });
		await header.click();
		await expect(names).toHaveText(order.map((n) => `Rank ${n}`));
		await header.click();
		await expect(names).toHaveText([...order].reverse().map((n) => `Rank ${n}`));
	}
	await page.reload();
	await expect(names).toHaveText(['Rank 2', 'Rank 1', 'Rank 0']);
});
