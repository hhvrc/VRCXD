import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test } from './fixtures';

const base = `/1/accounts/${ACCOUNT_ID}/favorites`;
const worlds = ['Alpha', 'Beta', 'Gamma'].map((targetName, i) => ({ targetName, targetId: `wrld_menu_${i}` }));

async function openWorlds(page: Page, duplicate = false, failSecond = false) {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	const slot = { type: 'world', name: 'worlds1', displayName: 'Remote', capacity: 100, visibility: 'private' };
	let remote = worlds.map((w, i) => ({ ...w, id: `fvrt_${i}`, groupName: slot.name, sortOrder: i }));
	let local = worlds.map((w) => ({ ...w, groupName: 'Mine' }));
	if (duplicate) local.push({ ...worlds[0], groupName: 'Other' });
	const groups = duplicate ? ['Mine', 'Other'] : ['Mine'];
	const deletes: string[] = [];
	await page.route((url) => url.pathname.startsWith(base), async (route) => {
		const url = new URL(route.request().url());
		const path = url.pathname.slice(base.length);
		if (route.request().method() === 'DELETE') {
			const id = path === '/local' ? url.searchParams.get('targetId') : path.slice(1);
			const group = url.searchParams.get('group');
			deletes.push(`${group ?? 'remote'}/${id}`);
			if (failSecond && deletes.length === 2) return route.fulfill({ status: 500, json: { title: 'Failed' } });
			if (path === '/local') local = local.filter((w) => w.targetId !== id || w.groupName !== group);
			else remote = remote.filter((w) => w.targetId !== id);
			return route.fulfill({ status: 204 });
		}
		const localGroups = groups.map((name) => ({ name, count: local.filter((w) => w.groupName === name).length, contains: true }));
		if (!path) return route.fulfill({ json: { groups: [slot], favorites: remote } });
		if (path === '/tags') return route.fulfill({ json: {} });
		if (path === '/slots') return route.fulfill({ json: [{ ...slot, count: remote.length }] });
		if (path === '/local') return route.fulfill({ json: local });
		if (path === '/local/groups') return route.fulfill({ json: localGroups });
		if (path === '/status') return route.fulfill({ json: true });
		if (path === '/picker') return route.fulfill({ json: { groups: [slot], current: slot, local: localGroups } });
		return route.abort();
	});
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	const grid = main.locator('[data-favorites-grid]');
	const alpha = grid.locator('div[role="button"]').filter({ hasText: 'Alpha' });
	await expect(alpha).toBeVisible();
	return { main, grid, alpha, deletes };
}

test('Delete in search removes the matching local copy even with the remote group selected', async ({ page }) => {
	const { main, alpha, deletes } = await openWorlds(page);
	await main.getByPlaceholder('Search', { exact: true }).fill('Alpha');
	await alpha.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Delete', exact: true }).click();
	await expect.poll(() => deletes).toEqual(['Mine/wrld_menu_0']);
});

test('Delete for a search result in two local groups asks which copy to remove', async ({ page }) => {
	const { main, alpha, deletes } = await openWorlds(page, true);
	await main.getByPlaceholder('Search', { exact: true }).fill('Alpha');
	await alpha.click({ button: 'right' });
	await page.getByRole('menuitem', { name: 'Delete', exact: true }).click();
	const dialog = page.getByRole('dialog', { name: 'Choose Group' });
	await expect(dialog).toBeVisible();
	expect(deletes).toEqual([]);
	await dialog.getByRole('button', { name: /Other/ }).click();
	await expect.poll(() => deletes).toEqual(['Other/wrld_menu_0']);
});

test('upstream #1191 New Instance from both world menus retains the favorites page and preselects the world', async ({ page }) => {
	const { main, alpha } = await openWorlds(page);
	for (const local of [false, true]) {
		if (local) {
			await main.getByRole('button', { name: /Mine/ }).click();
			await alpha.click({ button: 'right' });
		} else await alpha.getByRole('button', { name: 'Manage' }).click();
		await page.getByRole('menuitem', { name: 'New Instance', exact: true }).click();
		const dialog = page.getByRole('dialog', { name: 'New Instance' });
		await dialog.getByRole('tab', { name: 'Legacy' }).click();
		await expect(dialog.getByRole('textbox').first()).toHaveValue('wrld_menu_0');
		await page.keyboard.press('Escape');
		await expect(dialog).toBeHidden();
		await expect(alpha).toBeVisible();
	}
});

test('upstream #1671 a long world name leaves the invitation buttons inside the dialog', async ({ page }) => {
	const { alpha } = await openWorlds(page);
	const name = 'World'.repeat(50);
	await page.route('**/worlds/wrld_menu_0/live*', (route) => route.fulfill({ json: { name } }));
	await alpha.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'New Instance', exact: true }).click();
	const create = page.getByRole('dialog', { name: 'New Instance' });
	await create.getByRole('tab', { name: 'Legacy' }).click();
	await create.getByRole('button', { name: 'Invite', exact: true }).click();
	const invite = page.getByRole('dialog', { name: 'Invite', exact: true });
	await expect(invite.getByText(name, { exact: false }).first()).toBeVisible();
	await expect(invite.getByRole('button', { name: 'Invite With Message' })).toBeInViewport({ ratio: 1 });
	expect(await invite.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
});

for (const group of ['Mine', 'remote']) {
	test(`retry a partial bulk deletion in ${group} without repeating the first request`, async ({ page }) => {
		const { main, grid, deletes } = await openWorlds(page, false, true);
		if (group === 'Mine') await main.getByRole('button', { name: /Mine/ }).click();
		await main.getByRole('switch', { name: 'Edit Mode' }).click();
		await main.getByRole('button', { name: 'Select All', exact: true }).click();
		for (const count of [3, 2]) {
			await expect(grid.getByRole('checkbox', { checked: true })).toHaveCount(count);
			await main.getByRole('button', { name: 'Bulk Unfavorite' }).click();
			await page.getByRole('dialog', { name: `Delete ${count} favorites?` }).getByRole('button', { name: 'Confirm' }).click();
			await expect(grid.getByRole('checkbox')).toHaveCount(count === 3 ? 2 : 0);
		}
		expect(deletes).toEqual([0, 1, 1, 2].map((i) => `${group}/wrld_menu_${i}`));
	});
}
