import { ACCOUNT_ID, expect, friends, test } from './fixtures';

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('upstream #1535 a profile opens its Groups tab while membership data is loading', async ({ page }) => {
	await page.route(`**/users/${friends.alice.id}/groups`, (route) => route.fulfill({ json: [
		{ groupId: 'grp_example', name: 'Example Club', memberCount: 3, isRepresenting: true }
	] }));
	await page.goto('/user?id=' + friends.alice.id);
	const main = page.getByRole('main');
	await main.getByRole('tab', { name: 'Groups', exact: true }).click();
	await expect(main.getByRole('tabpanel').getByText('Example Club', { exact: true }).first()).toBeVisible();
});

test('upstream #476 Favorite Worlds searches other lists and clears back to the selected list', async ({ page }) => {
	let reads = 0;
	await page.route(`**/users/${friends.alice.id}/favorite-worlds`, (route) => {
		reads++;
		return route.fulfill({ json: [
			{ name: 'Museums', visibility: 'public', worlds: [{ id: 'wrld_art', name: 'Exhibition' }] },
			{ name: 'Night', visibility: 'public', worlds: [{ id: 'wrld_night', name: 'Starlight' }] }
		] });
	});
	await page.goto(`/user?id=${friends.alice.id}`);
	await page.getByRole('tab', { name: 'Favorite Worlds' }).click();
	const main = page.getByRole('main');
	await main.getByRole('button', { name: /Night/ }).click();
	const search = main.getByRole('textbox', { name: 'Search worlds' });
	await search.fill(' ExHiB ');
	await expect(main.getByRole('link', { name: 'Exhibition' })).toBeVisible();
	await expect(main.getByRole('link', { name: 'Starlight' })).toHaveCount(0);
	await search.clear();
	await expect(main.getByRole('link', { name: 'Starlight' })).toBeVisible();
	expect(reads).toBe(1);
});

test.describe('upstream #792 finding the instances shared with a user', () => {
	for (const [id, label] of [[ACCOUNT_ID, 'Play Time'], [friends.alice.id, 'Join Count']]) {
		test(`${label} opens previous instances from the keyboard`, async ({ page }) => {
			await page.route(`**/users/${id}/together`, (route) => route.fulfill({ json: { joinCount: 0, timeTogetherMs: 3600000, friendLog: [] } }));
			await page.goto(`/user?id=${id}`);
			const button = page.getByRole('main').getByRole('button', { name: new RegExp(label) });
			await expect(button).toContainText(id === ACCOUNT_ID ? '1h' : '-');
			await button.press('Enter');
			await expect(page.getByRole('dialog', { name: 'Previous Instances' })).toBeVisible();
		});
	}
});
