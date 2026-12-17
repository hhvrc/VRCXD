import type { Page } from '@playwright/test';
import { ACCOUNT_ID, control, expect, friends, test } from './fixtures';

// The friends sidebar on the right: how it is closed, reopened and sized.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const online = (page: Page) => page.getByText(/^ONLINE\s*―\s*\d+$/);
const asideWidth = async (page: Page) => (await page.locator('[data-pane]').nth(1).boundingBox())?.width ?? 0;

/** Drags the sidebar's handle to the window's right edge, which closes the sidebar. */
async function dragShut(page: Page) {
	const handle = await page.locator('[data-pane-resizer]').boundingBox();
	const size = page.viewportSize()!;
	await page.mouse.move(handle!.x + handle!.width / 2, handle!.y + handle!.height / 2);
	await page.mouse.down();
	await page.mouse.move(size.width - 2, handle!.y + handle!.height / 2, { steps: 20 });
	await page.mouse.up();
	await expect.poll(() => asideWidth(page)).toBeLessThan(2);
}

const expandButton = (page: Page) => page.getByRole('button', { name: 'Expand Sidebar' });

test('upstream #1672 a fully collapsed sidebar can be dragged open again', async ({ page }) => {
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	await dragShut(page);
	const handle = await page.locator('[data-pane-resizer]').boundingBox();
	const y = handle!.y + 120;
	await page.mouse.move(handle!.x, y);
	await page.mouse.down();
	await page.mouse.move(handle!.x - 300, y, { steps: 20 });
	await page.mouse.up();
	await expect.poll(() => asideWidth(page)).toBeGreaterThan(200);
	await expect(online(page)).toBeVisible();
});

test('upstream #1626 a wide saved friends sidebar leaves the main page usable on a narrower screen', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_rightSidebarWidth', '700'));
	await page.setViewportSize({ width: 820, height: 700 });
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	const main = page.locator('[data-pane]').first();
	await expect.poll(async () => (await main.boundingBox())!.width).toBeGreaterThan(100);
	await page.locator('a[href="/friends-locations"]').first().click();
	await expect(page).toHaveURL(/friends-locations$/);
	await expect.poll(async () => (await main.boundingBox())!.width).toBeGreaterThan(100);
});

test('upstream #796 the selected favorite group is populated on startup and reload', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_sidebarFavoriteGroups', JSON.stringify(['friend:group_1'])));
	await page.route((url) => url.pathname === `/1/accounts/${ACCOUNT_ID}/favorites` && url.searchParams.get('type') === 'friend', (route) =>
		route.fulfill({ json: {
			groups: [{ name: 'group_1', displayName: 'Selected' }, { name: 'group_2', displayName: 'Excluded' }],
			favorites: ['group_1', 'group_2'].map((groupName) => ({ groupName, targetId: friends.alice.id }))
		} })
	);
	const sidebar = page.locator('[data-pane]').nth(1);
	await page.goto('/feed');
	for (const reload of [false, true]) {
		if (reload) await page.reload();
		await expect(sidebar.getByRole('button', { name: /^Selected/i })).toBeVisible();
		await expect(sidebar.getByRole('button', { name: /^Excluded/i })).toHaveCount(0);
		await expect(sidebar.getByText(friends.alice.name)).toBeVisible();
	}
});

// Users saw the sidebar gone with only a drag grip left, and dragging it did not bring it back.
test('upstream #1666 #1923 a friends sidebar dragged shut has a button that opens it again, also after a reload', async ({ page }) => {
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	await expect(expandButton(page)).toHaveCount(0);
	await dragShut(page);
	// The layout is saved a moment after the drag.
	await expect.poll(() => page.evaluate(() => localStorage.getItem('paneforge:vrcx-main-layout-right-sidebar'))).toContain('"layout":[100,0]');

	await page.reload();
	await expect(expandButton(page)).toBeVisible();
	expect(await asideWidth(page)).toBeLessThan(2);

	await expandButton(page).click();
	await expect.poll(() => asideWidth(page)).toBeGreaterThan(100);
	await expect(online(page)).toBeVisible();
	await expect(expandButton(page)).toHaveCount(0);
});

// Users lost the sidebar on every visit to Friends Locations and had to drag it open each time.
test('upstream #1666 #1899 the friends sidebar stays open on Friends Locations', async ({ page }) => {
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	await page.locator('a[href="/friends-locations"]').first().click();
	await expect(page).toHaveURL(/friends-locations$/);
	await expect(online(page)).toBeVisible();
	expect(await asideWidth(page)).toBeGreaterThan(100);
});

// A sidebar the user had closed came back open after visiting a page that hides it.
test('upstream #1856 the friends sidebar keeps being closed or open across a page that hides it', async ({ page }) => {
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	const open = await asideWidth(page);

	// Open before: open after. The pages are reached by their shortcut keys (g, then a letter),
	// which navigate inside the app as the nav does.
	const go = async (key: string, path: string) => {
		await page.keyboard.press('g');
		await page.keyboard.press(key);
		await expect(page).toHaveURL(new RegExp(`${path}$`));
	};
	await go('i', '/friend-list');
	await expect(online(page)).toHaveCount(0);
	await go('f', '/feed');
	await expect.poll(() => asideWidth(page)).toBeGreaterThan(open - 5);

	// Closed before: closed after, through both kinds of page.
	await dragShut(page);
	await go('l', '/friends-locations');
	await go('i', '/friend-list');
	await go('f', '/feed');
	await expect(expandButton(page)).toBeVisible();
	expect(await asideWidth(page)).toBeLessThan(2);
});

// The sidebar grew and shrank with the window instead of keeping its width.
test('upstream #249 #1636 resizing the window leaves the friends sidebar at the width it was dragged to', async ({ page }) => {
	await page.setViewportSize({ width: 1400, height: 800 });
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	const handle = await page.locator('[data-pane-resizer]').boundingBox();
	const initialWidth = await asideWidth(page);
	await page.mouse.move(handle!.x + handle!.width / 2, handle!.y + 200);
	await page.mouse.down();
	await page.mouse.move(handle!.x - 80, handle!.y + 200, { steps: 10 });
	await page.mouse.up();
	await expect.poll(() => asideWidth(page)).toBeGreaterThan(initialWidth + 50);
	const dragged = await asideWidth(page);

	for (const width of [1800, 1200, 1400]) {
		await page.setViewportSize({ width, height: 800 });
		await expect.poll(async () => Math.abs((await asideWidth(page)) - dragged)).toBeLessThan(3);
	}
});

// A sidebar that was closed opened again on the way back from Friends Locations.
test('upstream #1461 a closed friends sidebar stays closed coming back from Friends Locations', async ({ page }) => {
	await page.goto('/feed');
	await expect(online(page)).toBeVisible();
	await dragShut(page);
	await page.locator('a[href="/friends-locations"]').first().click();
	await expect(page).toHaveURL(/friends-locations$/);
	await page.locator('a[href="/feed"]').first().click();
	await expect(page).toHaveURL(/feed$/);
	await expect(expandButton(page)).toBeVisible();
	expect(await asideWidth(page)).toBeLessThan(2);
});

// The group of friends sharing an instance folded, and was open again the next time.
test('upstream #1097 the folded Same Instance section is still folded after a reload', async ({ page }) => {
	await control(`/friends/${friends.bob.id}/online?location=${encodeURIComponent('wrld_e2e_lobby:1001~region(eu)')}`);
	try {
		await page.goto('/feed');
		const sidebar = page.locator('[data-pane]').nth(1);
		const header = sidebar.getByRole('button', { name: /^SAME INSTANCE/ });
		// Under Same Instance and under Online.
		await expect(sidebar.getByText(friends.bob.name)).toHaveCount(2);
		await header.click();
		await expect(sidebar.getByText(friends.bob.name)).toHaveCount(1);
		await page.reload();
		await expect(header).toBeVisible();
		await expect(sidebar.getByText(friends.bob.name)).toHaveCount(1);
	} finally {
		await control(`/friends/${friends.bob.id}/offline`);
	}
});
