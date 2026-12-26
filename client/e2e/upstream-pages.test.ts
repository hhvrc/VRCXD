import type { Locator, Page } from '@playwright/test';
import { ACCOUNT_ID, API_TOKEN, control, expect, friends, test, waitForSidebar } from './fixtures';

// Pages: dashboards, the activity tab, the log tables and lists, the charts and settings.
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

/** The app's own pages, reached as its shortcut keys do, without loading the app again. */
async function go(page: Page, key: string, path: string) {
	await page.keyboard.press('g');
	await page.keyboard.press(key);
	await expect(page).toHaveURL(new RegExp(`${path}$`));
}

const dashboardWith = (panel: unknown) => ({
	VRCX_dashboardConfigs: { dashboards: [{ id: 'e2e', name: 'E2E', icon: 'ri-dashboard-line', rows: [{ direction: 'horizontal', panels: [panel] }] }] }
});

// A Friend Log panel on a dashboard said No data although the page itself had rows.
test('upstream #1759 #1762 a Friend Log panel on a dashboard shows the log', async ({ page }) => {
	await settings(page, dashboardWith('friend-log'));
	const reads: string[] = [];
	page.on('request', (request) => {
		if (request.method() === 'GET' && request.url().includes('/1/accounts/') && request.url().includes('/friend-log')) reads.push(request.url());
	});
	await page.goto('/dashboard/e2e');
	await waitForSidebar(page);
	await control('/friend-log/dashboard');
	await expect(page.getByRole('cell', { name: 'E2E Log dashboard' })).toHaveCount(2);
	expect(reads).toEqual([]);
});

// Hide Unfriends left the whole Friend Log saying No data.
test('upstream #1446 #776 #916 Hide Unfriends hides only the unfriended entries', async ({ page }) => {
	await control('/friend-log/filtered');
	await page.goto('/friend-log');
	const rows = page.getByRole('row').filter({ hasText: 'E2E Log filtered' });
	await expect(rows).toHaveCount(2);
	await settings(page, { VRCX_hideUnfriends: true });
	await page.goto('/friend-log');
	await expect(rows).toHaveCount(1);
	await expect(rows).toContainText('New friend');
});

// The dashboard's feed ignored the table density every other table follows.
test('upstream #1731 the dashboard feed follows the table density', async ({ page }) => {
	await settings(page, { ...dashboardWith({ key: 'widget:feed', config: { filters: [] } }), VRCX_tableDensity: 'standard' });
	// The widget reads the feed topic, so a friend coming online writes the row it shows.
	await control(`/friends/${friends.bob.id}/online?location=wrld_e2e_feed:1`);
	await page.goto('/dashboard/e2e');
	const cell = page.getByRole('cell').filter({ hasText: friends.bob.name }).first();
	await expect(cell).toBeVisible();
	const padding = () => cell.evaluate((el) => parseFloat(getComputedStyle(el).paddingTop));
	const standard = await padding();

	await page.evaluate(() => localStorage.setItem('VRCX_tableDensity', '"compact"'));
	await page.reload();
	await expect(cell).toBeVisible();
	expect(await padding()).toBeLessThan(standard);
});

test('upstream #724 a long saved account list still leaves the login form reachable', async ({ page }) => {
	await page.route('**/1/accounts', (route) => route.fulfill({ json: Array.from({ length: 40 }, (_, i) => ({
		userId: 'usr_saved_' + i, displayName: 'Saved Account ' + i, hasSavedCredentials: true, sessionValid: false
	})) }));
	await page.goto('/');
	const last = page.getByRole('button', { name: 'Saved Account 39' });
	await last.scrollIntoViewIfNeeded();
	await expect(last).toBeInViewport();
	await expect(page.locator('#vrchat-username')).toBeInViewport();
});

test('upstream #407 the unfriend button can be reached on a narrow friends table', async ({ page }) => {
	await page.setViewportSize({ width: 1100, height: 800 });
	await page.goto('/friend-list');
	const unfriend = page.getByRole('button', { name: 'Unfriend ' + friends.alice.name, exact: true });
	await unfriend.scrollIntoViewIfNeeded();
	await expect(unfriend).toBeInViewport();
	await unfriend.click({ trial: true });
});

test('upstream #475 #1094 the sidebar lists a group and folds its instances independently', async ({ page }) => {
	await page.route('**/group-instances', (route) => route.fulfill({ json: ['A', 'B'].map((key, i) => ({
		groupId: 'grp_' + key, groupName: 'Club ' + key, location: 'wrld_club:' + (i + 1), userCount: i + 2, capacity: 16
	})) }));
	await page.goto('/feed');
	await page.getByRole('tab', { name: /Groups \(2\)/ }).click();
	const header = page.getByRole('button', { name: 'Club A – 1' });
	await header.click();
	await expect(page.getByText('(2/16)', { exact: true })).toHaveCount(0);
	await expect(page.getByText('(3/16)', { exact: true })).toBeVisible();
	await header.press('Enter');
	await expect(page.getByText('(2/16)', { exact: true })).toBeVisible();
});

test('upstream #247 the feed keeps the favorites-only filter across reloads', async ({ page }) => {
	await page.goto('/feed');
	const star = page.getByRole('main').getByRole('button', { name: 'Filter favorites only' });
	await star.click();
	await expect(star).toHaveAttribute('aria-pressed', 'true');
	await page.reload();
	await expect(star).toHaveAttribute('aria-pressed', 'true');
});

test('upstream #468 the sidebar and menu use the same distinct Ask Me and Busy colors', async ({ page }) => {
	await page.goto('/feed');
	await waitForSidebar(page);
	const colors = await page.evaluate(() => ['askme', 'busy'].map((status) => {
		const dot = document.createElement('i');
		document.body.append(dot);
		dot.className = 'status-icon ' + status;
		const sidebar = getComputedStyle(dot, '::after').backgroundColor;
		dot.className = 'x-user-status ' + status;
		const menu = getComputedStyle(dot).backgroundColor;
		dot.remove();
		return [sidebar, menu];
	}));
	expect(colors).toEqual([['rgb(233, 124, 3)', 'rgb(233, 124, 3)'], ['rgb(200, 9, 40)', 'rgb(200, 9, 40)']]);
});

test('upstream #822 accessible status indicators can be disabled again', async ({ page }) => {
	await settings(page, { VRCX_accessibleStatusIndicators: true });
	await page.goto('/feed');
	await expect(page.locator('html')).toHaveClass(/accessible-status-indicators/);
	await page.evaluate(() => localStorage.setItem('VRCX_accessibleStatusIndicators', 'false'));
	await page.reload();
	await waitForSidebar(page);
	await expect(page.locator('html')).not.toHaveClass(/accessible-status-indicators/);
});

test('upstream #282 clearing search results on page two also removes the previous page', async ({ page }) => {
	const offsets: number[] = [];
	await page.route(/\/search\/users\?/, (route) => {
		const offset = Number(new URL(route.request().url()).searchParams.get('offset'));
		offsets.push(offset);
		return route.fulfill({ json: Array.from({ length: 60 }, (_, i) => ({ id: 'usr_' + (i + offset), displayName: 'Example ' + (i + offset) })) });
	});
	await page.goto('/search');
	const main = page.getByRole('main');
	const search = main.getByPlaceholder('Search', { exact: true });
	await search.fill('Example');
	await search.press('Enter');
	await main.getByRole('button', { name: /→/ }).click();
	await expect(main.getByText('Example 60', { exact: true })).toBeVisible();
	await main.getByRole('button', { name: 'Clear Search Results' }).click();
	await expect(main.getByRole('button', { name: /←/ })).toHaveCount(0);
	await page.keyboard.press('Alt+ArrowLeft');
	expect(offsets).toEqual([0, 60]);
});

// The feed page holds the newest rows from the feed topic, so a change shows without a read of GET /feed.
test('a friend coming online shows in the feed with no refetch of the feed', async ({ page }) => {
	let reads = 0;
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/feed\\?`), (route) => {
		reads++;
		return route.continue();
	});
	await page.goto('/feed');
	await expect.poll(() => reads).toBeGreaterThan(0);
	const opened = reads;
	await control(`/friends/${friends.carol.id}/online?location=wrld_e2e_feed_live:1`);
	await expect(page.getByRole('cell').filter({ hasText: friends.carol.name }).first()).toBeVisible();
	expect(reads).toBe(opened);
});

/** Answers the Activity tab's data: the friend online for two hours a day over the last three days. */
async function activity(page: Page, gate?: () => Promise<void>) {
	const at = (daysAgo: number, hour: number) => {
		const date = new Date();
		date.setDate(date.getDate() - daysAgo);
		date.setHours(hour, 0, 0, 0);
		return date.toISOString();
	};
	const events = [3, 2, 1].flatMap((day) => [
		{ createdAt: at(day, 10), type: 'Online' },
		{ createdAt: at(day, 12), type: 'Offline' }
	]);
	await page.route(new RegExp(`/users/${friends.alice.id}/activity\\?`), async (route) => {
		await gate?.();
		await route.fulfill({ json: { events, selfVisits: [] } });
	});
}

async function openActivity(page: Page): Promise<Locator> {
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog', { name: 'User details' }).filter({ hasText: friends.alice.name });
	await popup.getByRole('tab', { name: 'Activity' }).click();
	await expect(popup.getByRole('img', { name: 'Online activity heatmap' })).toBeVisible();
	return popup;
}

test('the user activity tab uses the selected language for event counts and peak weekdays', async ({ page }) => {
	await settings(page, { VRCX_appLanguage: 'ja' });
	await activity(page);
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	const popup = page.getByRole('dialog').filter({ hasText: friends.alice.name });
	await popup.getByRole('tab', { name: 'アクティビティ' }).click();
	await expect(popup.getByText('3 個のオンラインイベント')).toBeVisible();
	await expect(popup.getByText(/^[日月火水木金土]曜日$/)).toBeVisible();
});

// A refresh flashed the first load's "preparing data" note over the charts, and the exclude-hours
// setting vanished when it left the overlap with nothing to show.
test('upstream #1761 refreshing the activity tab keeps its charts, and an empty overlap keeps its settings', async ({ page }) => {
	let release = () => {};
	let held: Promise<void> | undefined;
	await activity(page, async () => held);
	await page.goto('/friend-list');
	const popup = await openActivity(page);
	// Nothing of one's own to overlap with: the section says so and keeps the switch.
	await expect(popup.getByText('Online Overlap')).toBeVisible();
	await expect(popup.getByRole('img', { name: 'Online overlap heatmap' })).toHaveCount(0);
	await expect(popup.getByRole('switch').first()).toBeVisible();

	held = new Promise<void>((resolve) => (release = resolve));
	const asked = page.waitForRequest(/\/activity\?/);
	await popup.getByRole('button', { name: /refresh/i }).last().click();
	await asked;
	await expect(popup.getByRole('img', { name: 'Online activity heatmap' })).toBeVisible();
	await expect(popup.getByText(/preparing data/i)).toHaveCount(0);
	release();
});

// The period chosen on the activity tab was forgotten.
test('upstream #1761 the activity period chosen is kept for the session', async ({ page }) => {
	await activity(page);
	await page.goto('/friend-list');
	let popup = await openActivity(page);
	const period = () => popup.getByRole('combobox').filter({ hasText: /days|all/i });
	await period().click();
	await page.getByRole('option', { name: /90/ }).click();
	await expect(period()).toContainText('90');
	await page.keyboard.press('Escape');
	await expect(popup).toBeHidden();

	popup = await openActivity(page);
	await expect(period()).toContainText('90');
});

// Each filter picked took more of the toolbar until the search box was gone.
test('upstream #1835 picking many notification filters leaves the search box its width', async ({ page }) => {
	await settings(page, {
		VRCX_notificationTableFilters: ['requestInvite', 'invite', 'requestInviteResponse', 'inviteResponse', 'friendRequest', 'ignoredFriendRequest', 'message', 'boop', 'group.announcement', 'group.invite']
	});
	await page.setViewportSize({ width: 1100, height: 720 });
	await page.goto('/notification');
	const search = page.getByRole('main').getByPlaceholder('Search');
	const filter = page.getByRole('main').locator('[data-slot="select-trigger"]').first();
	await expect(filter).toContainText('Invite');
	const searchBox = (await search.boundingBox())!;
	const filterBox = (await filter.boundingBox())!;
	expect(searchBox.width).toBeGreaterThanOrEqual(190);
	expect(filterBox.x + filterBox.width).toBeLessThanOrEqual(searchBox.x);
});

// In Japanese the user pop-up's tabs broke onto a second line.
test('upstream #1887 the user pop-up keeps every tab on one line in Japanese', async ({ page }) => {
	await settings(page, { VRCX_appLanguage: 'ja' });
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	const tabs = page.getByRole('dialog').getByRole('tab');
	await expect(tabs.filter({ hasText: '情報' })).toBeVisible();
	const lines = await tabs.evaluateAll((all) =>
		all.map((tab) => {
			const range = document.createRange();
			range.selectNodeContents(tab);
			return new Set([...range.getClientRects()].filter((r) => r.width > 0).map((r) => Math.round(r.top + r.height / 2))).size;
		})
	);
	expect(lines.length).toBeGreaterThanOrEqual(8);
	expect(lines).toEqual(lines.map(() => 1));
});

// Longer translations did not fit the notification settings' controls.
test("upstream #1893 the notification settings' controls hold their longer translations", async ({ page }) => {
	await settings(page, { VRCX_appLanguage: 'ja' });
	await page.setViewportSize({ width: 1100, height: 720 });
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: '通知' }).click();
	const triggers = page.locator('main main [data-slot="select-trigger"]').filter({ visible: true });
	await expect(triggers.first()).toBeVisible();
	const clipped = await page.locator('main main').evaluate((main) => {
		const outside: string[] = [];
		if (main.scrollWidth > main.clientWidth + 1) outside.push('page');
		for (const el of main.querySelectorAll<HTMLElement>('[data-slot="select-trigger"], [data-slot="select-trigger"] *, button'))
			// Only what is translated: a text-to-speech voice's name is the system's, and is shortened.
			if (el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 1 && /[\u3040-\u30ff\u4e00-\u9fff]/.test(el.textContent ?? '')) outside.push(el.textContent!.trim());
		return outside;
	});
	expect(clipped).toEqual([]);
});

test('upstream #1150 #1144 an empty day still lets you select a recorded date and switch chart themes', async ({ page }) => {
	await page.clock.setFixedTime(new Date(2026, 5, 15, 12));
	await page.emulateMedia({ colorScheme: 'light' });
	const joinedAt = new Date(2026, 5, 12, 12).toISOString();
	const leftAt = new Date(2026, 5, 12, 13).toISOString();
	const stay = { id: 1, userId: ACCOUNT_ID, displayName: 'Me', location: 'wrld_club:1', worldName: 'Club', joinedAt, leftAt, time: 3600000 };
	await page.route(/\/activity\/dates$/, (route) => route.fulfill({ json: [joinedAt] }));
	await page.route(/\/activity\?/, (route) => {
		const from = new URL(route.request().url()).searchParams.get('from');
		const currentUserData = from === new Date(2026, 5, 12).toISOString() ? [stay] : [];
		return route.fulfill({ json: { currentUserData, detailData: {} } });
	});
	await page.goto('/charts-instance');
	const main = page.getByRole('main');
	await main.getByRole('button', { name: '2026-06-15' }).click();
	await page.locator('[role="gridcell"][data-value="2026-06-12"]').click();
	await expect(main.getByText('1h 0s', { exact: true })).toBeVisible();
	const chart = main.locator('[_echarts_instance_]').first();
	const original = await chart.getAttribute('_echarts_instance_');
	await page.emulateMedia({ colorScheme: 'dark' });
	await expect(chart).not.toHaveAttribute('_echarts_instance_', original!);
	await expect(chart.locator('canvas').first()).toBeVisible();
});

// Previous Day on a day nothing was played jumped to the very first day recorded.
test('upstream #1543 Previous Day from a day without activity goes to the last day that has some', async ({ page }) => {
	const day = (daysAgo: number) => {
		const date = new Date();
		date.setDate(date.getDate() - daysAgo);
		date.setHours(12, 0, 0, 0);
		return date;
	};
	const key = (date: Date) => `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
	await page.route(/\/activity\/dates$/, (route) => route.fulfill({ json: [day(400).toISOString(), day(9).toISOString(), day(2).toISOString()] }));
	await page.goto('/charts-instance');
	const main = page.getByRole('main');
	await expect(main.getByText(key(day(0)))).toBeVisible();
	const previous = main.getByRole('button', { name: 'Previous Day' });
	await previous.click();
	await expect(main.getByText(key(day(2)))).toBeVisible();
	await previous.click();
	await expect(main.getByText(key(day(9)))).toBeVisible();
});

// Every favorite had to be ticked one by one.
test('upstream #1500 #1501 favorites are all selected and all deselected with one button', async ({ page }) => {
	const group = `E2E Select ${Date.now()}`;
	const headers = { Authorization: `Bearer ${API_TOKEN}` };
	for (const targetId of ['wrld_e2e_lobby', 'wrld_e2e_second']) {
		const added = await page.request.post(`/1/accounts/${ACCOUNT_ID}/favorites/local`, { headers, data: { type: 'world', targetId, group } });
		expect(added.status()).toBe(204);
	}
	await page.goto('/favorite-worlds');
	const main = page.getByRole('main');
	await main.getByText(group).first().click();
	await main.getByRole('switch', { name: 'Edit Mode' }).click();
	const boxes = main.getByRole('checkbox');
	await expect(boxes).toHaveCount(2);

	await main.getByRole('button', { name: 'Select All', exact: true }).click();
	for (const box of await boxes.all()) await expect(box).toBeChecked();
	await main.getByRole('button', { name: 'Deselect All' }).click();
	for (const box of await boxes.all()) await expect(box).not.toBeChecked();

	for (const targetId of ['wrld_e2e_lobby', 'wrld_e2e_second']) await page.request.delete(`/1/accounts/${ACCOUNT_ID}/favorites/local`, { headers, params: { type: 'world', targetId, group } });
});

// One friend among many could not be found in the Mutual Friend Network.
test('upstream #1568 the Mutual Friend Network is searched by name and goes to the friend picked', async ({ page }) => {
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/mutuals$`), async (route) => {
		const response = await route.fetch();
		const snapshot = await response.json();
		await route.fulfill({
			response,
			json: {
				...snapshot,
				friends: { [friends.alice.id]: [friends.bob.id], [friends.bob.id]: [friends.alice.id], [friends.carol.id]: [friends.alice.id] },
				names: { [friends.alice.id]: friends.alice.name, [friends.bob.id]: friends.bob.name, [friends.carol.id]: friends.carol.name },
				optedOut: false
			}
		});
	});
	await page.goto('/charts-mutual');
	await page.getByRole('combobox').filter({ hasText: 'Go to friend' }).click();
	const popover = page.locator('[data-slot="popover-content"]');
	await expect(popover.getByRole('button')).toHaveCount(3);

	await popover.getByRole('textbox').fill('bob');
	await expect(popover.getByRole('button')).toHaveText([friends.bob.name]);
	await popover.getByRole('button').click();
	await expect(page.getByRole('combobox').filter({ hasText: friends.bob.name })).toBeVisible();
});

// Bulk unfriend: the confirmation closed and nothing happened.
test('upstream #167 #834 #1452 bulk unfriend removes every friend selected', async ({ page }) => {
	const removed: string[] = [];
	// The shared fake keeps its friends: the removals are answered here.
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/friends/usr_e2e_\\w+$`), async (route) => {
		if (route.request().method() !== 'DELETE') return route.fallback();
		removed.push(new URL(route.request().url()).pathname.split('/').pop()!);
		await route.fulfill({ status: 204 });
	});
	await page.goto('/friend-list');
	const main = page.getByRole('main');
	const row = (name: string) => main.getByRole('row').filter({ hasText: name });
	await expect(row(friends.carol.name)).toBeVisible();
	await main.getByRole('switch', { name: 'Bulk Unfriend' }).click();
	for (const friend of [friends.alice, friends.carol]) await row(friend.name).getByRole('checkbox').click();
	await main.getByRole('button', { name: 'Bulk Unfriend Selection' }).click();
	const dialog = page.getByRole('dialog', { name: 'Delete 2 friends?' });
	await expect(dialog).toContainText(friends.alice.name);
	await expect(dialog).toContainText(friends.carol.name);
	await expect(dialog).not.toContainText(friends.bob.name);
	expect(removed).toEqual([]);
	await dialog.getByRole('button', { name: 'Confirm' }).click();

	await expect(page.getByText('Unfriended 2 friends.')).toBeVisible();
	expect(removed.sort()).toEqual([friends.alice.id, friends.carol.id]);
	await page.keyboard.press('Escape');
	await expect(row(friends.alice.name)).toHaveCount(0);
	await expect(row(friends.carol.name)).toHaveCount(0);
	await expect(row(friends.bob.name)).toBeVisible();
});

// The Player List's table was back in its first state after looking at another page.
test('the Player List receives the Photon lobby without a REST read', async ({ page }) => {
	const reads: string[] = [];
	page.on('request', (request) => {
		if (new URL(request.url()).pathname.endsWith('/photon')) reads.push(request.url());
	});
	await page.goto('/player-list');
	await waitForSidebar(page);
	await expect(page.getByRole('main').getByRole('columnheader').filter({ hasText: 'Display Name' })).toBeVisible();
	await expect(page.getByText('Waiting for the Photon lobby…')).toHaveCount(0);
	await expect(page.getByText('The server could not open the Photon lobby.')).toHaveCount(0);
	expect(reads).toEqual([]);
});

test('upstream #1546 the Player List keeps its column widths across pages', async ({ page }) => {
	await page.goto('/player-list');
	const header = page.getByRole('main').getByRole('columnheader').filter({ hasText: 'Display Name' });
	const width = async () => (await header.boundingBox())!.width;
	const before = await width();
	await header.hover();
	const grip = (await header.locator('.cursor-col-resize').boundingBox())!;
	await page.mouse.move(grip.x + grip.width / 2, grip.y + grip.height / 2);
	await page.mouse.down();
	await page.mouse.move(grip.x + 120, grip.y + grip.height / 2, { steps: 8 });
	await page.mouse.up();
	await expect.poll(width).toBeGreaterThan(before + 60);
	const resized = await width();

	await go(page, 'f', '/feed');
	await go(page, 'p', '/player-list');
	await expect.poll(async () => Math.abs((await width()) - resized)).toBeLessThan(3);
});

// Moving quickly over icons with tooltips left a tooltip stuck on screen until a click.
test('upstream #1746 moving quickly over tooltips leaves none behind', async ({ page }) => {
	await page.route(/\/instances\/live\?/, (route) => route.fulfill({ json: { instance: { userCount: 2, capacity: 8, queueSize: 3, ageGate: true, roleRestricted: true } } }));
	await page.goto('/world?id=wrld_e2e_lobby');
	const main = page.getByRole('main');
	const icons = [main.locator('.lucide-square-stack'), main.locator('.lucide-id-card'), main.locator('.lucide-user-lock')];
	await expect(icons[2].first()).toBeVisible();
	const tooltips = page.locator('[data-slot="tooltip-content"]');
	for (let round = 0; round < 3; round++) for (const icon of icons) await icon.first().hover();
	await expect(tooltips).toHaveCount(1);
	await expect(tooltips).toContainText('Role Restricted');

	// The blank header: the nav at the left edge has tooltips of its own.
	await page.mouse.move(640, 5, { steps: 3 });
	await expect(tooltips).toHaveCount(0);
});

// Clickable things kept the arrow cursor. The original answered with a switch, then dropped it and
// gave its controls the pointer outright.
test('upstream #1585 buttons and tabs show the pointer cursor', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	const tab = page.getByRole('tab', { name: 'Interface' });
	await expect(tab).toHaveCSS('cursor', 'pointer');
	await tab.click();
	await expect(page.getByRole('main').getByRole('switch').first()).toHaveCSS('cursor', 'pointer');
});

/** A PC whose game log has these users join the lobby, a minute apart, in this order. */
async function inInstance(userIds: string[]) {
	await control('/desktop/connect');
	await control(`/desktop/instance?location=${encodeURIComponent('wrld_e2e_lobby:1001~region(eu)')}&players=${userIds.join(',')}`);
}

async function leaveInstance() {
	await control('/desktop/instance/leave');
	await control('/desktop/disconnect');
}

// The Player List's Timer sort gave the same order twice in a row, and its Rank column could not
// be sorted or showed nothing.
test('upstream #1405 #1232 #1236 the Player List sorts by timer both ways and by rank', async ({ page }) => {
	await inInstance(['usr_e2e_stranger', friends.alice.id, 'usr_e2e_other']);
	try {
		await page.goto('/player-list');
		const main = page.getByRole('main');
		const rows = (pattern: RegExp) =>
			main
				.getByRole('row')
				.allTextContents()
				.then((all) => all.flatMap((row) => pattern.exec(row)?.[1] ?? []));
		// The account itself entered the instance before anyone joined it.
		const names = () => rows(/(usr_e2e_stranger|usr_e2e_other|Alice Example|E2E Tester)/);
		const ranks = () => rows(/(Visitor|New User|Known User)/);
		await expect.poll(async () => (await names()).length).toBe(4);
		const click = (name: string) => main.getByRole('columnheader').filter({ hasText: name }).getByText(name).click();
		const latestFirst = ['usr_e2e_other', 'Alice Example', 'usr_e2e_stranger', 'E2E Tester'];
		for (const expected of [latestFirst, [...latestFirst].reverse(), latestFirst]) {
			await click('Timer');
			expect(await names()).toEqual(expected);
		}

		const ascending = ['Visitor', 'Visitor', 'New User', 'Known User'];
		await expect.poll(async () => (await ranks()).length).toBe(4);
		await click('Rank');
		const first = await ranks();
		await click('Rank');
		const second = await ranks();
		expect([first, second]).toContainEqual(ascending);
		expect(second).toEqual([...first].reverse());
	} finally {
		await leaveInstance();
	}
});

// Opening the game log as a panel used to leave the rows empty.
test('upstream #1762 #800 #803 the dashboard game log opens the previous instance from a location row', async ({ page }) => {
	await settings(page, dashboardWith('game-log'));
	await inInstance(['usr_e2e_previous']);
	try {
		await page.goto('/dashboard/e2e');
		await waitForSidebar(page);
		const main = page.getByRole('main');
		await expect(main.getByText('usr_e2e_previous', { exact: true }).first()).toBeVisible();
		await main.getByText('E2E Lobby', { exact: false }).first().click({ button: 'right' });
		await page.getByRole('menuitem', { name: 'Show Previous Instances' }).click();
		await expect(page.getByRole('dialog', { name: 'Instance Info' })).toContainText('usr_e2e_previous');
	} finally {
		await leaveInstance();
	}
});

// Friends could not be told from strangers among the game log's joins and leaves.
test('upstream #469 friends are marked in the game log', async ({ page }) => {
	await inInstance(['usr_e2e_passerby', friends.alice.id]);
	try {
		await page.goto('/game-log');
		const main = page.getByRole('main');
		await expect(main.getByRole('row').filter({ hasText: friends.alice.name }).first()).toContainText('💚');
		const stranger = main.getByRole('row').filter({ hasText: 'usr_e2e_passerby' }).first();
		await expect(stranger).toBeVisible();
		await expect(stranger).not.toContainText(/💚|⭐/);
	} finally {
		await leaveInstance();
	}
});

/** The fonts the page's text is drawn with, in order. */
const fonts = (page: Page) => page.evaluate(() => getComputedStyle(document.body).fontFamily.replaceAll('"', "'"));

// The font could not be changed.
test('upstream #1276 a font of your own is set in Settings and kept', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Interface' }).click();
	await page.getByRole('main').getByRole('button', { name: /Inter/ }).click();
	await page.getByRole('menuitemcheckbox', { name: 'Custom' }).click();
	const dialog = page.getByRole('dialog').filter({ has: page.getByPlaceholder("'My Font', Arial, sans-serif") });
	await dialog.getByPlaceholder("'My Font', Arial, sans-serif").fill("'Courier New', monospace");
	await dialog.getByRole('button', { name: 'OK' }).click();
	await expect.poll(() => fonts(page)).toContain("'Courier New', monospace");
	expect(await fonts(page)).not.toContain('Inter');

	await page.reload();
	await expect.poll(() => fonts(page)).toContain("'Courier New', monospace");
});

// Chinese text was drawn with a Japanese font's shapes, with no other to choose.
test('upstream #1239 Chinese gets its own CJK font first, and the system font can be chosen', async ({ page }) => {
	await settings(page, { VRCX_appLanguage: 'zh-CN' });
	await page.goto('/feed');
	await expect
		.poll(async () => {
			const list = await fonts(page);
			const at = (name: string) => list.indexOf(name);
			return at('Noto Sans SC') > 0 && at('Noto Sans SC') < at('Noto Sans JP');
		})
		.toBe(true);

	await page.evaluate(() => localStorage.setItem('VRCX_cjkFontPack', '"system"'));
	await page.reload();
	await expect.poll(() => fonts(page)).not.toContain('Noto Sans SC');
	expect(await fonts(page)).toContain('system-ui');
});

test('custom navigation uses the chosen language in the menu and dialog', async ({ page }) => {
	await settings(page, { VRCX_appLanguage: 'ja' });
	await page.goto('/feed');
	await waitForSidebar(page);
	await page.locator('a[href="/feed"]').first().click({ button: 'right' });
	await page.getByRole('menuitem', { name: 'ナビゲーションの編集' }).click();
	const dialog = page.getByRole('dialog', { name: 'ナビゲーションメニューのカスタマイズ' });
	await expect(dialog.getByRole('button', { name: 'フォルダを追加' })).toBeVisible();
});

test('the narrow friends sidebar keeps its search and actions on screen', async ({ page }) => {
	await page.setViewportSize({ width: 1024, height: 768 });
	await page.goto('/feed');
	await waitForSidebar(page);
	const sidebar = page.locator('[data-pane]').nth(1);
	for (const name of ['Quick Search...', 'Refresh friends', 'Notification Center', 'Settings']) {
		await expect(sidebar.getByRole('button', { name })).toBeInViewport({ ratio: 0.99 });
	}
});
