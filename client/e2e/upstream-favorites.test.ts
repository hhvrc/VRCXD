import type { Page } from '@playwright/test';
import { ACCOUNT_ID, API_TOKEN, expect, test } from './fixtures';

// The Favorites pages' edit mode, local groups and Local History. The shared fake account has no
// VRChat favorites, so those reads are answered here; local groups are the server's own unless a
// test says otherwise.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const api = `/1/accounts/${ACCOUNT_ID}`;
const id = (prefix: string, digit: number) => `${prefix}_${String(digit).repeat(8)}-1111-1111-1111-111111111111`;

/** One VRChat favorite group holding the given items, the last one the newest favorite. */
async function vrchatFavorites(page: Page, type: 'world' | 'avatar', items: { targetId: string; targetName: string; authorName?: string; missing?: boolean; releaseStatus?: string }[]) {
	const group = { type, name: `${type}s1`, displayName: 'E2E Slot', visibility: 'private' };
	await page.route(new RegExp(`${api}/favorites\\?type=`), (route) =>
		route.fulfill({
			json: {
				groups: [group],
				favorites: items.map((item, i) => ({ id: `fvrt_${i}`, type, groupName: group.name, createdAt: `2026-01-0${i + 1}T00:00:00Z`, releaseStatus: 'public', ...item }))
			}
		})
	);
	await page.route(
		(url) => url.pathname === `${api}/favorites/slots`,
		(route) => route.fulfill({ json: [{ ...group, capacity: 100, count: items.length }] })
	);
}

/** Answers the local groups with one, and records what is added to it. */
async function localGroup(page: Page, name: string) {
	const added: unknown[] = [];
	await page.route(new RegExp(`${api}/favorites/local/groups\\?`), (route) => route.fulfill({ json: [{ name, count: 0 }] }));
	await page.route(new RegExp(`${api}/favorites/local(\\?.*)?$`), async (route) => {
		if (route.request().method() !== 'POST') return route.fulfill({ json: [] });
		added.push(route.request().postDataJSON());
		await route.fulfill({ status: 204 });
	});
	return added;
}

test('upstream #1496 deleted and private favorites reveal and copy their full ID without opening details', async ({ page }) => {
	const deleted = id('wrld', 1);
	const hidden = id('wrld', 2);
	await page.addInitScript(() => {
		navigator.clipboard.writeText = async (text) => localStorage.setItem('copiedFavorite', text);
	});
	await localGroup(page, 'Local Worlds');
	await vrchatFavorites(page, 'world', [
		{ targetId: deleted, targetName: deleted, missing: true },
		{ targetId: hidden, targetName: 'Private World', releaseStatus: 'private' },
		{ targetId: id('wrld', 3), targetName: 'Public World' }
	]);
	await page.goto('/favorite-worlds');
	const grid = page.locator('[data-favorites-grid]');
	await expect(grid.getByRole('button', { name: 'Copy ID', exact: true })).toHaveCount(2);
	for (const [name, target] of [[deleted, deleted], ['Private World', hidden]]) {
		const copy = grid.getByRole('button').filter({ hasText: name }).getByRole('button', { name: 'Copy ID', exact: true });
		await copy.hover();
		await expect(page.locator('[data-slot="tooltip-content"]').filter({ hasText: target }).first()).toBeVisible();
		await copy.click();
		await expect.poll(() => page.evaluate(() => localStorage.getItem('copiedFavorite'))).toBe(target);
		await expect(page.getByRole('dialog')).toHaveCount(0);
	}
});

// The avatar import's local group list opened but nothing in it could be picked.
test('upstream #261 #1458 a local group is picked in the avatar import and the avatars go into it', async ({ page }) => {
	const avatar = id('avtr', 1);
	const added = await localGroup(page, 'E2E Local Avatars');
	await page.route(new RegExp(`${api}/avatars/${avatar}/details$`), (route) => route.fulfill({ json: { avatar: { id: avatar, name: 'E2E Imported', authorName: 'Someone', releaseStatus: 'public' } } }));
	await page.goto('/favorite-avatars');
	await page.getByRole('main').getByRole('button', { name: 'More', exact: true }).click();
	await page.getByRole('menuitem', { name: 'Import' }).click();
	const dialog = page.getByRole('dialog', { name: 'Avatar Favorites Import' });
	await dialog.locator('textarea').fill(avatar);
	await dialog.getByRole('button', { name: 'Process List' }).click();
	await expect(dialog.getByRole('cell', { name: 'E2E Imported' })).toBeVisible();

	await dialog.getByRole('combobox').nth(1).click();
	await page.getByRole('option', { name: /E2E Local Avatars/ }).click();
	await expect(dialog.getByRole('combobox').nth(1)).toContainText('E2E Local Avatars');
	await dialog.getByRole('button', { name: 'Import Avatars' }).click();

	await expect.poll(() => added).toEqual([{ type: 'Avatar', targetId: avatar, group: 'E2E Local Avatars' }]);
});

// Upstream resolved this by removing the private row with its Delete button.
test('upstream #272 #1609 a private world can be left out of a bulk world import', async ({ page }) => {
	const hidden = id('wrld', 8);
	const visible = id('wrld', 9);
	const added = await localGroup(page, 'Selected Worlds');
	await vrchatFavorites(page, 'world', []);
	for (const [target, name, releaseStatus] of [[hidden, 'Hidden World', 'private'], [visible, 'Visible World', 'public']]) {
		await page.route((url) => url.pathname === `${api}/worlds/${target}/live`, (route) => route.fulfill({ json: { id: target, name, releaseStatus } }));
	}
	await page.goto('/favorite-worlds');
	await page.getByRole('main').getByRole('button', { name: 'More', exact: true }).click();
	await page.getByRole('menuitem', { name: 'Import' }).click();
	const dialog = page.getByRole('dialog', { name: 'World Favorites Import' });
	await dialog.locator('textarea').fill([hidden, visible].join('\n'));
	await dialog.getByRole('button', { name: 'Process List' }).click();
	await expect(dialog.getByRole('cell', { name: 'Visible World' })).toBeVisible();
	const row = dialog.getByRole('row').filter({ hasText: 'Hidden World' });
	await expect(row.getByText('Private')).toBeVisible();
	await row.getByRole('button', { name: 'Delete' }).click();
	await dialog.getByRole('combobox').nth(1).click();
	await page.getByRole('option', { name: /Selected Worlds/ }).click();
	await dialog.getByRole('button', { name: 'Import Worlds' }).click();
	await expect.poll(() => added).toEqual([{ type: 'World', targetId: visible, group: 'Selected Worlds' }]);
});

test('upstream #272 #1019 export a world list with optional author names for sharing', async ({ page }) => {
	const world = id('wrld', 7);
	await localGroup(page, 'Local Worlds');
	await vrchatFavorites(page, 'world', [{ targetId: world, targetName: 'E2E World', authorName: 'A, B' }]);
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await expect(main.getByText('E2E World', { exact: true })).toBeVisible();
	await main.getByRole('button', { name: 'More', exact: true }).click();
	await page.getByRole('menuitem', { name: 'Export' }).click();
	const dialog = page.getByRole('dialog', { name: 'World Favorites Export' });
	const csv = dialog.locator('textarea');
	await expect(csv).toHaveValue(`${world},E2E World\nID,Name`);
	await dialog.getByText('Author Name', { exact: true }).click();
	await expect(csv).toHaveValue(`${world},E2E World,"A, B"\nID,Name,Author Name`);
});

// Edit mode could only move favorites between VRChat's groups, not into a local one.
test('upstream #555 #1186 #945 favorites chosen in edit mode are copied into a local group', async ({ page }) => {
	const worlds = [2, 3].map((n) => ({ targetId: id('wrld', n), targetName: `E2E Favorite World ${n}` }));
	const added = await localGroup(page, 'E2E Local Worlds');
	await vrchatFavorites(page, 'world', worlds);
	for (const { targetId, targetName } of worlds) {
		await page.route(new RegExp(`${api}/worlds/${targetId}/live$`), (route) => route.fulfill({ json: { id: targetId, name: targetName } }));
	}
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await expect(main.getByText('E2E Favorite World 2')).toBeVisible();
	await main.getByRole('switch', { name: 'Edit Mode' }).click();
	await expect(main.getByRole('checkbox')).toHaveCount(2);
	for (const box of await main.getByRole('checkbox').all()) await box.click();
	await main.getByRole('button', { name: 'Copy', exact: true }).click();

	const dialog = page.getByRole('dialog', { name: 'World Favorites Import' });
	for (const { targetName } of worlds) await expect(dialog.getByRole('cell', { name: targetName })).toBeVisible();
	await dialog.getByRole('combobox').nth(1).click();
	await page.getByRole('option', { name: /E2E Local Worlds/ }).click();
	await dialog.getByRole('button', { name: 'Import Worlds' }).click();

	await expect.poll(() => added).toHaveLength(2);
	for (const { targetId } of worlds) expect(added).toContainEqual({ type: 'World', targetId, group: 'E2E Local Worlds' });
});

test('upstream #1176 edit mode lets a local avatar be selected and cleared', async ({ page }) => {
	await vrchatFavorites(page, 'avatar', []);
	const group = 'Local Avatar Group';
	await page.route((url) => url.pathname === `${api}/favorites/local/groups`, (route) => route.fulfill({ json: [{ name: group, count: 1 }] }));
	await page.route((url) => url.pathname === `${api}/favorites/local`, (route) =>
		route.fulfill({ json: [{ targetId: id('avtr', 7), targetName: 'Local Cat', groupName: group }] })
	);
	await page.goto('/favorite-avatars');
	const main = page.getByRole('main');
	await main.getByText(group, { exact: true }).first().click();
	await expect(main.getByText('Local Cat')).toBeVisible();
	await main.getByRole('switch', { name: 'Edit Mode' }).click();
	const box = main.getByRole('checkbox');
	await box.click();
	await expect(box).toBeChecked();
	await main.getByRole('button', { name: 'Clear', exact: true }).click();
	await expect(box).not.toBeChecked();
});

// In edit mode Clear and Copy did nothing on avatars, and their sort could not be changed.
test('upstream #1350 edit mode on avatar favorites clears, copies and re-sorts', async ({ page }) => {
	const [zed, alpha] = [id('avtr', 3), id('avtr', 4)];
	// Zed was favorited after Alpha, so it comes first by date and last by name.
	await vrchatFavorites(page, 'avatar', [
		{ targetId: alpha, targetName: 'E2E Alpha' },
		{ targetId: zed, targetName: 'E2E Zed' }
	]);
	await page.route(new RegExp(`${api}/avatars/${zed}/details$`), (route) => route.fulfill({ json: { avatar: { id: zed, name: 'E2E Zed', releaseStatus: 'public' } } }));
	await page.goto('/favorite-avatars');
	const main = page.getByRole('main');
	const cards = main.locator('div[role="button"]').filter({ hasText: /E2E (Alpha|Zed)/ });
	const names = () => cards.allTextContents().then((all) => all.map((text) => /E2E (Alpha|Zed)/.exec(text)![1]));
	const sortBy = async (label: string) => {
		await main.getByRole('combobox').filter({ hasText: /Sort (by date|alphabetically)/ }).click();
		await page.getByRole('option', { name: label }).click();
	};
	await sortBy('Sort by date');
	await expect.poll(names).toEqual(['Zed', 'Alpha']);
	await sortBy('Sort alphabetically');
	await expect.poll(names).toEqual(['Alpha', 'Zed']);

	await main.getByRole('switch', { name: 'Edit Mode' }).click();
	const boxes = main.getByRole('checkbox');
	await boxes.nth(0).click();
	await boxes.nth(1).click();
	await main.getByRole('button', { name: 'Clear', exact: true }).click();
	for (const box of await boxes.all()) await expect(box).not.toBeChecked();

	await boxes.nth(1).click();
	await main.getByRole('button', { name: 'Copy', exact: true }).click();
	await expect(page.getByRole('dialog', { name: 'Avatar Favorites Import' }).getByRole('cell', { name: 'E2E Zed' })).toBeVisible();
});

// Moving a favorite world to a local collection took finding the world again elsewhere.
test("upstream #1251 a favorite world's Edit Favorite adds it to a local group", async ({ page }) => {
	const group = `E2E Moved ${Date.now()}`;
	await vrchatFavorites(page, 'world', [{ targetId: 'wrld_e2e_lobby', targetName: 'E2E Lobby' }]);
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await main.locator('div[role="button"]').filter({ hasText: 'E2E Lobby' }).getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Edit Favorite' }).click();
	const dialog = page.getByRole('dialog', { name: 'Choose Group' });
	await dialog.getByPlaceholder('New local group').fill(group);
	await dialog.getByRole('button', { name: 'Add', exact: true }).click();
	await expect(dialog.getByRole('button', { name: `${group} (1)` })).toBeVisible();
	await page.keyboard.press('Escape');
	await expect(main.locator('div[role="button"]').filter({ hasText: group })).toContainText('1');

	await page.request.delete(`${api}/favorites/local`, { headers: { Authorization: `Bearer ${API_TOKEN}` }, params: { type: 'world', targetId: 'wrld_e2e_lobby', group } });
});

/** Opens Local History, answered with two avatars until it is cleared. */
async function history(page: Page) {
	const calls: string[] = [];
	let entries = [5, 6].map((n) => ({ id: id('avtr', n), name: `E2E Worn ${n}`, authorName: 'Someone', lastUsedAt: '2026-01-02T03:04:05Z', isCurrent: false }));
	await page.route(new RegExp(`${api}/avatar-history$`), async (route) => {
		if (route.request().method() !== 'DELETE') return route.fulfill({ json: entries });
		calls.push('clear');
		entries = [];
		await route.fulfill({ status: 204 });
	});
	await vrchatFavorites(page, 'avatar', []);
	await page.goto('/favorite-avatars');
	const main = page.getByRole('main');
	const card = main.locator('div[role="button"]').filter({ hasText: /^\s*Local History/ });
	await card.click();
	await expect(main.getByText('E2E Worn 5')).toBeVisible();
	return { calls, card, main };
}

// Deleted and taken-down avatars piled up in Local History with no way to empty it.
test('upstream #1322 the avatar Local History is cleared after a confirm', async ({ page }) => {
	const { calls, card, main } = await history(page);
	await card.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Clear' }).click();
	expect(calls).toEqual([]);
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();

	await expect.poll(() => calls).toEqual(['clear']);
	await expect(card).toContainText('0/100');
	await expect(main.getByText('E2E Worn 5')).toHaveCount(0);
});

// Selecting an avatar from Local History left the whole window blank.
test('upstream #350 #1304 an avatar is selected from Local History and the page stays', async ({ page }) => {
	const errors: Error[] = [];
	page.on('pageerror', (error) => errors.push(error));
	const selected: string[] = [];
	await page.route(new RegExp(`${api}/avatars/[^/]+/select$`), async (route) => {
		selected.push(new URL(route.request().url()).pathname.split('/').at(-2)!);
		await route.fulfill({ status: 204 });
	});
	const { main } = await history(page);
	await main.locator('div[role="button"]').filter({ hasText: 'E2E Worn 5' }).getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Select Avatar' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();

	await expect(main.getByText('Avatar changed')).toBeVisible();
	expect(selected).toEqual([id('avtr', 5)]);
	await expect(main.getByText('E2E Worn 5')).toBeVisible();
	await expect(main.getByText('E2E Worn 6')).toBeVisible();
	expect(errors).toEqual([]);
});
