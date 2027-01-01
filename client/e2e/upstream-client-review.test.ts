import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, friends, test, waitForSidebar } from './fixtures';

// Closed upstream items about what the browser draws, which only a real page can show.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** Sets browser settings before the app starts, once, so a later change in the page is kept. */
async function settings(page: Page, values: Record<string, unknown>) {
	await page.addInitScript((entries) => {
		for (const [key, value] of entries) if (localStorage.getItem(key) === null) localStorage.setItem(key, value);
	}, Object.entries(values).map(([key, value]) => [key, JSON.stringify(value)] as const));
}

const moderation = (i: number) => ({
	id: `pmod_${i}`,
	sourceUserId: ACCOUNT_ID,
	sourceDisplayName: 'E2E Tester',
	targetUserId: `usr_blocked_${i}`,
	targetDisplayName: `Blocked ${String(i).padStart(3, '0')}`,
	type: 'block',
	// Newest first is the page's own order, so row 0 comes first.
	createdAt: new Date(Date.UTC(2026, 0, 1) - i * 60_000).toISOString()
});

/** The account's moderations, answered here so the shared fake keeps none; a delete takes its row out. */
async function moderations(page: Page, count: number) {
	let rows = Array.from({ length: count }, (_, i) => moderation(i));
	const deleted: string[] = [];
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/moderations(/.*)?$`), async (route) => {
		if (route.request().method() !== 'DELETE') return route.fulfill({ json: rows });
		const target = new URL(route.request().url()).pathname.split('/').at(-2)!;
		deleted.push(target);
		rows = rows.filter((row) => row.targetUserId !== target);
		return route.fulfill({ status: 204 });
	});
	return deleted;
}

// Every removal threw the list back to its first page, so clearing out old blocks meant paging to
// the same place again each time.
test('upstream #1722 #932 #1443 Shift deletes a moderation at once and the table stays on its page', async ({ page }) => {
	const deleted = await moderations(page, 60);
	await settings(page, { VRCX_tablePageSize: 20 });
	await page.goto('/moderation');
	const main = page.getByRole('main');
	await main.getByRole('button', { name: 'Page 3', exact: true }).click();
	const row = main.getByRole('row').filter({ hasText: 'Blocked 045' });
	await expect(row).toBeVisible();

	// Without Shift it asks first.
	await row.getByRole('button', { name: 'Delete moderation' }).click();
	await expect(page.getByRole('alertdialog').or(page.getByRole('dialog'))).toBeVisible();
	await page.keyboard.press('Escape');
	expect(deleted).toEqual([]);

	await page.keyboard.down('Shift');
	await row.getByRole('button', { name: 'Delete moderation' }).click();
	await page.keyboard.up('Shift');
	await expect(row).toHaveCount(0);
	expect(deleted).toEqual(['usr_blocked_45']);
	await expect(main.getByRole('row').filter({ hasText: 'Blocked 046' })).toBeVisible();
	await expect(main.getByRole('row').filter({ hasText: 'Blocked 000' })).toHaveCount(0);
});

// Compact was as tight as the tables went. The setting was also only reachable from the menu.
test('upstream #1833 the dense table density fits more rows than compact', async ({ page }) => {
	await moderations(page, 20);
	await settings(page, { VRCX_tableDensity: 'compact' });
	const row = page.getByRole('main').getByRole('row').filter({ hasText: 'Blocked 003' });
	const height = async () => (await row.boundingBox())!.height;
	await page.goto('/moderation');
	await expect(row).toBeVisible();
	const compact = await height();

	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('main').getByRole('tab', { name: 'Interface' }).click();
	await page.getByRole('main').locator('[data-slot="select-trigger"]').filter({ hasText: 'Compact' }).click();
	await page.getByRole('option', { name: 'Dense' }).click();

	await page.goto('/moderation');
	await expect(row).toBeVisible();
	expect(await height()).toBeLessThan(compact);
});

// The list kept its height whatever the window's, and long names drew over the next column.
test('upstream #1560 #1654 a log table fills the window and clips a cell to its column', async ({ page }) => {
	await moderations(page, 60);
	await page.addInitScript(() => localStorage.setItem('vrcx:table:moderation', JSON.stringify({ columnSizing: { type: 30 } })));
	await page.setViewportSize({ width: 1280, height: 600 });
	await page.goto('/moderation');
	const main = page.getByRole('main');
	const cell = main.getByRole('row').filter({ hasText: 'Blocked 001' }).getByRole('cell').nth(2);
	await expect(cell).toHaveText('Block');
	// Wider than its column, so only clipping keeps it off its neighbour.
	const box = await cell.evaluate((el) => ({ over: el.scrollWidth > el.clientWidth, overflow: getComputedStyle(el).overflowX }));
	expect(box).toEqual({ over: true, overflow: 'hidden' });

	const table = main.locator('.data-table');
	const short = (await table.boundingBox())!.height;
	await page.setViewportSize({ width: 1280, height: 900 });
	await expect.poll(async () => (await table.boundingBox())!.height).toBe(short + 300);
});

// The tick belonged to the row's place on the page: the friend in the same place on the next page
// looked picked too, one click away from being unfriended.
test('upstream #833 #1502 bulk unfriend keeps each tick with its friend across pages', async ({ page }) => {
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/friends/details$`), async (route) => {
		const response = await route.fetch();
		const data = await response.json();
		const many = Array.from({ length: 45 }, (_, i) => ({ ...data.friends[0], userId: `usr_bulk_${i}`, displayName: `Bulk ${i}`, friendNumber: i + 1 }));
		await route.fulfill({ response, json: { ...data, friends: many } });
	});
	await settings(page, { VRCX_tablePageSize: 20 });
	await page.goto('/friend-list');
	const main = page.getByRole('main');
	await main.getByRole('switch', { name: 'Bulk Unfriend Mode' }).click();
	const ticks = main.getByRole('checkbox', { name: /^Select Bulk/ });
	await expect(ticks).toHaveCount(20);
	const picked = await ticks.nth(4).getAttribute('aria-label');
	await ticks.nth(4).click();
	await expect(ticks.nth(4)).toBeChecked();

	await main.getByRole('button', { name: 'Page 2', exact: true }).click();
	await expect(main.getByRole('checkbox', { name: picked!, exact: true })).toHaveCount(0);
	await expect(ticks).toHaveCount(20);
	await expect(main.getByRole('checkbox', { name: /^Select Bulk/, checked: true })).toHaveCount(0);

	await main.getByRole('button', { name: 'Page 1', exact: true }).click();
	await expect(main.getByRole('checkbox', { name: /^Select Bulk/, checked: true })).toHaveCount(1);
	await expect(main.getByRole('checkbox', { name: picked!, exact: true })).toBeChecked();
});

// Scrolling My Avatars jumped back up by itself as rows came and went.
test('upstream #1754 #1756 My Avatars stays where it was scrolled to', async ({ page }) => {
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/avatars(\\?.*)?$`), async (route) => {
		const response = await route.fetch();
		const [mine] = await response.json();
		await route.fulfill({ response, json: Array.from({ length: 400 }, (_, i) => ({ ...mine, avatar: { ...mine.avatar, id: `avtr_scroll_${i}`, name: `Scroll ${i}` } })) });
	});
	await settings(page, { VRCX_MyAvatarsViewMode: 'grid' });
	await page.goto('/my-avatars');
	const grid = page.getByRole('main').locator('[data-avatar-grid]');
	await expect(grid.locator('.avatar-card-wrapper').first()).toBeVisible();
	await grid.hover();
	let last = 0;
	for (let i = 0; i < 6; i++) {
		await page.mouse.wheel(0, 700);
		await expect.poll(() => grid.evaluate((el) => el.scrollTop)).toBeGreaterThan(last);
		// Two frames for the rows to be swapped, which is when it used to jump.
		last = await grid.evaluate((el) => new Promise<number>((done) => requestAnimationFrame(() => requestAnimationFrame(() => done(el.scrollTop)))));
	}
	const settled = await grid.evaluate((el) => new Promise<number>((done) => setTimeout(() => done(el.scrollTop), 500)));
	expect(settled).toBeGreaterThanOrEqual(last);
	// The cards in view do not lie over each other.
	const tops = await grid.locator('.avatar-card-wrapper').evaluateAll((els) => els.map((el) => { const r = el.getBoundingClientRect(); return [Math.round(r.left), Math.round(r.top)].join(); }));
	expect(new Set(tops).size).toBe(tops.length);
});

// Native parts of the page, such as scroll bars and date pickers, stayed light in the dark theme.
test('upstream #606 #241 the dark theme reaches the native controls and the settings tabs', async ({ page }) => {
	await page.emulateMedia({ colorScheme: 'dark' });
	await settings(page, { VRCX_ThemeMode: 'system' });
	await page.goto('/settings');
	await waitForSidebar(page);
	expect(await page.evaluate(() => getComputedStyle(document.documentElement).colorScheme)).toBe('dark');
	const [text, back] = await page.getByRole('main').getByRole('tab').first().evaluate((el) => {
		// The tab's own colours as the canvas reads them, whatever notation the theme uses.
		const context = document.createElement('canvas').getContext('2d', { willReadFrequently: true })!;
		const light = (color: string) => {
			context.clearRect(0, 0, 1, 1);
			context.fillStyle = color;
			context.fillRect(0, 0, 1, 1);
			const [r, g, b] = context.getImageData(0, 0, 1, 1).data;
			return (r + g + b) / 3;
		};
		return [light(getComputedStyle(el).color), light(getComputedStyle(document.body).backgroundColor)];
	});
	expect(back).toBeLessThan(80);
	expect(text).toBeGreaterThan(back + 60);
});

// A press inside a pop-up that ended outside it, as when selecting text, closed the pop-up.
test('upstream #306 dragging out of a dialog keeps it open', async ({ page }) => {
	await page.goto('/moderation');
	await waitForSidebar(page);
	await page.keyboard.press('Shift+?');
	const dialog = page.getByRole('dialog');
	await expect(dialog).toBeVisible();
	const box = (await dialog.boundingBox())!;
	await page.mouse.move(box.x + box.width / 2, box.y + 20);
	await page.mouse.down();
	await page.mouse.move(5, 5, { steps: 5 });
	await page.mouse.up();
	await expect(dialog).toBeVisible();
	// A press that starts outside still closes it.
	await page.mouse.click(5, 5);
	await expect(dialog).toBeHidden();
});

// With one friend's profile still loading, the next one opened showed the first one's location.
test("upstream #703 a profile that answers late does not put its location on the next one", async ({ page }) => {
	let release!: () => void;
	const held = new Promise<void>((done) => (release = done));
	const alicePath = `/1/users/${friends.alice.id}`;
	const requested = page.waitForRequest((request) => new URL(request.url()).pathname === alicePath);
	await page.route((url) => url.pathname === alicePath, async (route) => {
		await held;
		await route.continue();
	});
	await page.goto(`/user?id=${friends.alice.id}`);
	await requested;
	await waitForSidebar(page);
	await page.evaluate((href) => {
		const link = Object.assign(document.createElement('a'), { href, textContent: 'next' });
		document.body.append(link);
		link.click();
	}, `/user?id=${friends.bob.id}`);
	// The link opens Bob over Alice. Her page should still receive its own response.
	const dialog = page.getByRole('dialog', { name: 'User details' });
	const bob = dialog.getByRole('button', { name: friends.bob.name, exact: true });
	await expect(bob).toBeVisible();
	release();
	const alice = page.locator('main [data-slot="user-details"]');
	await expect(alice.getByRole('button', { name: 'E2E Lobby', exact: true, includeHidden: true })).toBeVisible();

	// Bob's activity can legitimately include earlier visits to the same lobby.
	// Only his Info tab describes where he is now.
	const info = dialog.getByRole('tabpanel', { name: 'Info', exact: true });
	await expect(bob).toBeVisible();
	await expect(dialog.getByText('Offline', { exact: true }).first()).toBeVisible();
	await expect(info).toBeVisible();
	await expect(info.getByText('Current Instance', { exact: true })).toHaveCount(0);
	await expect(info.getByText('E2E Lobby')).toHaveCount(0);
	await expect(info.getByText(friends.alice.name)).toHaveCount(0);
});

// A line drawn over the image took the clicks meant for the buttons on it.
test("upstream #1456 every button on an avatar's gallery takes a click", async ({ page }) => {
	await page.route(/\/avatars\/avtr_e2e_mine\/gallery$/, (route) => route.fulfill({
		json: [1, 2, 3].map((order) => ({ id: `file_gallery_${order}`, order, versions: [{ file: { url: '' } }] }))
	}));
	await page.goto('/avatar?id=avtr_e2e_mine');
	const main = page.getByRole('main');
	await main.getByRole('button', { name: 'Next', exact: true }).click();
	await expect(main.getByText('2/3')).toBeVisible();
	for (const name of ['Move Left', 'Move Right', 'Delete Image', 'Previous', 'Next']) {
		// A trial click fails when anything else would receive it.
		await main.getByRole('button', { name, exact: true }).last().click({ trial: true });
	}
});

// The select opened nothing on a group whose visibility VRChat fixes, and looked broken.
test('upstream #1518 a group that fixes its member visibility shows the select disabled', async ({ page }) => {
	await page.route(`**/users/${ACCOUNT_ID}/groups`, (route) => route.fulfill({ json: ['default', 'private'].map((privacy) => ({
		id: `grp_row_${privacy}`, groupId: `grp_${privacy}`, name: `Club ${privacy}`, ownerId: 'usr_someone', memberCount: 3,
		privacy, memberVisibility: privacy === 'default' ? 'visible' : 'hidden', isRepresenting: false, mutualGroup: false
	})) }));
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	await waitForSidebar(page);
	const main = page.locator('[data-slot="user-details"]');
	await main.getByRole('tab', { name: 'Groups', exact: true }).click();
	await main.getByRole('button', { name: 'Edit Mode' }).click();
	const visibility = (name: string) => main.locator('div').filter({ has: page.getByRole('checkbox', { name: `Select ${name}` }) }).last().locator('[data-slot="select-trigger"]');
	await expect(visibility('Club default')).toBeEnabled();
	await expect(visibility('Club private')).toBeDisabled();
});

// A name or description without a place to break ran off the side of the pop-up.
test('upstream #482 #1313 a group with one long word stays inside its page, and words stay whole', async ({ page }) => {
	const long = 'W'.repeat(400);
	await page.route(/\/groups\/grp_e2e_mine\/details(\?.*)?$/, async (route) => {
		const response = await route.fetch();
		const body = JSON.parse((await response.text()).replaceAll('E2E Own Group', long));
		const described = (value: unknown): void => {
			if (!value || typeof value !== 'object') return;
			for (const inner of Object.values(value)) described(inner);
			if ((value as { name?: string }).name === long) (value as { description?: string }).description = `Ordinary words here ${long}`;
		};
		described(body);
		await route.fulfill({ response, json: body });
	});
	await page.goto('/group?id=grp_e2e_mine');
	const description = page.getByRole('main').locator('pre').filter({ hasText: 'Ordinary words here' });
	await expect(description).toBeVisible();
	const seen = await description.evaluate((el) => ({ wide: el.scrollWidth > el.clientWidth, breaks: getComputedStyle(el).wordBreak }));
	expect(seen).toEqual({ wide: false, breaks: 'normal' });
	expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
});
