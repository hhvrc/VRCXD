import { expect, test } from './fixtures';

// A local favourite group is VRCXD's own: adding to one and taking out of it again goes to the
// server, which finds the item by its type, id and group name in the DELETE's query.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('upstream #1231 #1232 a world is added to a local group and taken out of it again', async ({ page }) => {
	// A name of its own each run, with characters a query string has to encode.
	const group = `E2E & Local+ ${Date.now()}`;
	const deletes: { status: number; query: Record<string, string> }[] = [];
	page.on('response', (response) => {
		const url = new URL(response.url());
		if (response.request().method() === 'DELETE' && url.pathname.endsWith('/favorites/local')) deletes.push({ status: response.status(), query: Object.fromEntries(url.searchParams) });
	});
	await page.goto('/world?id=wrld_e2e_lobby');
	await page.getByRole('main').getByRole('button', { name: 'Favorites', exact: true }).first().click();
	const dialog = page.getByRole('dialog', { name: 'Choose Group' });
	await dialog.getByPlaceholder('New local group').fill(group);
	await dialog.getByRole('button', { name: 'Add', exact: true }).click();
	const added = dialog.getByRole('button', { name: `${group} (1)` });
	await expect(added).toBeVisible();

	await added.click();
	// A local group is its items, so the emptied one is gone from the list.
	await expect(dialog.getByRole('button').filter({ hasText: group })).toHaveCount(0);
	expect(deletes).toEqual([{ status: 204, query: { type: 'world', targetId: 'wrld_e2e_lobby', group } }]);
});
