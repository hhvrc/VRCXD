import type { Page } from '@playwright/test';
import { ACCOUNT_ID, control, expect, friends, test, waitForSidebar } from './fixtures';

// A world's instance list and what each instance says about itself. The fake VRChat has one
// instance with a friend in it; what it cannot say (a queue, a closed instance, a full one) is
// patched into the server's answers.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const WORLD = 'wrld_e2e_lobby';
const ROOM = `${WORLD}:1001~region(eu)`;

/** Answers the instance info the client asks for, by location. */
async function instanceSays(page: Page, instanceFor: (location: string) => Record<string, unknown>) {
	await page.route(/\/instances\/live\?/, async (route) => {
		const location = new URL(route.request().url()).searchParams.get('location')!;
		await route.fulfill({ json: { instance: { location, ...instanceFor(location) } } });
	});
}

/** Changes the server's answer about the world. */
async function worldSays(page: Page, patch: Record<string, unknown>) {
	await page.route(/\/worlds\/wrld_e2e_lobby\/live$/, async (route) => {
		const response = await route.fetch();
		await route.fulfill({ response, json: { ...(await response.json()), ...patch } });
	});
}

const roomNames = (page: Page) => page.getByRole('main').getByText(/^#(1001|5555|9999)\b/);

test('upstream #373 Online For has an exact timestamp on hover', async ({ page }) => {
	await control(`/friends/${friends.carol.id}/online?location=${encodeURIComponent(ROOM)}`);
	await page.goto('/user?id=' + friends.carol.id);
	const label = page.getByRole('main').getByText('Online For', { exact: true });
	await expect(label.locator('xpath=ancestor::*[@title][1]')).toHaveAttribute('title', /\d{2}:\d{2}:\d{2}/);
});

test('upstream #1641 a user in a world shows the instance occupancy and capacity', async ({ page }) => {
	await control(`/friends/${friends.bob.id}/online?location=${encodeURIComponent(ROOM)}`);
	await instanceSays(page, () => ({ userCount: 7, capacity: 16 }));
	await page.goto('/user?id=' + friends.bob.id);
	await expect(page.getByRole('main').getByText('7/16', { exact: true })).toBeVisible();
});

test('upstream #1736 closing an owned room requires confirmation from the location bar', async ({ page }) => {
	await instanceSays(page, () => ({ ownerId: ACCOUNT_ID, userCount: 3, capacity: 16 }));
	await page.goto('/world?id=' + WORLD);
	await page.getByRole('main').getByRole('button', { name: 'Close Instance' }).first().click();
	await expect(page.getByText(/nobody will be able to join/)).toBeVisible();
	await page.getByRole('button', { name: 'Cancel', exact: true }).click();
	await expect(page.getByText(/nobody will be able to join/)).toHaveCount(0);
});

test('upstream #1478 world rooms refresh individually and offer history only for a recent visit', async ({ page }) => {
	const other = WORLD + ':9999~region(eu)';
	const refreshes: string[] = [];
	const history: string[] = [];
	await worldSays(page, { instances: [['1001~region(eu)', 3], ['9999~region(eu)', 1]] });
	await page.route(/\/instances\/live\?/, (route) => {
		const query = new URL(route.request().url()).searchParams;
		const location = query.get('location')!;
		if (query.get('refresh') === 'true') refreshes.push(location);
		return route.fulfill({ json: {
			instance: { location, userCount: refreshes.includes(location) ? 9 : 3, capacity: 16 },
			lastJoinedAt: location === other ? new Date().toISOString() : null
		} });
	});
	await page.route(/\/previous-instances\/players\?/, (route) => {
		history.push(new URL(route.request().url()).searchParams.get('location')!);
		return route.fulfill({ json: { players: [], stays: [] } });
	});
	await page.goto('/world?id=' + WORLD);
	const main = page.getByRole('main');
	const refresh = main.getByRole('button', { name: 'Refresh Instance Info' });
	await expect(refresh).toHaveCount(2);
	await refresh.first().click();
	await expect(main.getByText('9/16', { exact: true })).toHaveCount(1);
	expect(refreshes).toEqual([ROOM]);
	expect(history).toEqual([]);
	const previous = main.getByRole('button', { name: 'Previous Instance Info' });
	await expect(previous).toHaveCount(1);
	await main.locator('.lucide-map-pin').last().hover();
	await expect(page.locator('[data-slot="tooltip-content"]').filter({ hasText: 'Last Join' })).toBeVisible();
	await previous.click();
	await expect(page.getByRole('dialog', { name: 'Instance Info' })).toBeVisible();
	await expect.poll(() => history).toEqual([other]);
});

// An instance with nothing to report but a queue showed no queue indicator.
test('upstream #1860 an instance whose only extra is a queue shows its queue size', async ({ page }) => {
	await instanceSays(page, () => ({ userCount: 4, capacity: 16, queueSize: 7 }));
	await page.goto(`/world?id=${WORLD}`);
	const count = page.getByRole('main').getByText('4/16');
	await expect(count).toBeVisible();
	const info = count.locator('xpath=ancestor::div[1]');
	await expect(info.getByText('7', { exact: true })).toBeVisible();
});

// Users missed that an instance was full or age gated once the red text was gone; and an instance
// restricted to a role looked like any other, so joining it failed without a reason.
test('upstream #1712 #1817 a full, age-gated or role-restricted instance is marked in red', async ({ page }) => {
	await instanceSays(page, () => ({ userCount: 16, capacity: 16, hasCapacityForYou: false, ageGate: true, roleRestricted: true }));
	await page.goto(`/world?id=${WORLD}`);
	const count = page.getByRole('main').getByText('16/16');
	await expect(count).toBeVisible();
	const info = count.locator('xpath=ancestor::div[1]');
	// Red: more red than green or blue, whatever the theme's exact shade.
	const isRed = (selector: string) =>
		info.locator(selector).first().evaluate((el) => {
			const canvas = document.createElement('canvas').getContext('2d')!;
			canvas.fillStyle = getComputedStyle(el).color;
			canvas.fillRect(0, 0, 1, 1);
			const [r, g, b] = canvas.getImageData(0, 0, 1, 1).data;
			return r > 150 && r > g * 1.8 && r > b * 1.8;
		});
	expect(await isRed('span:has-text("16/16")')).toBe(true);
	expect(await isRed('.lucide-id-card')).toBe(true);
	expect(await isRed('.lucide-user-lock')).toBe(true);

	await info.locator('.lucide-user-lock').hover();
	await expect(page.getByRole('tooltip').or(page.locator('[data-slot="tooltip-content"]')).filter({ hasText: 'Role Restricted' }).first()).toBeVisible();
});

// Closed instances cluttered the list, and nothing could hide them.
test('upstream #1925 #1392 turning closed instances off in Settings takes them out of the list', async ({ page }) => {
	await worldSays(page, { instances: [['1001~region(eu)', 3], ['9999~region(eu)', 1]] });
	await instanceSays(page, (location) => (location === ROOM ? { closedAt: '2026-01-01T00:00:00.000Z' } : { userCount: 1, capacity: 16 }));

	// Shown by default, with the closed warning.
	await page.goto(`/world?id=${WORLD}`);
	await expect(roomNames(page)).toHaveCount(2);

	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Interface' }).click();
	const toggle = page.getByRole('main').locator('label').filter({ hasText: /closed instances/i }).getByRole('switch');
	await expect(toggle).toBeChecked();
	await toggle.click();
	await expect(toggle).not.toBeChecked();

	await page.goto(`/world?id=${WORLD}`);
	await expect(roomNames(page)).toHaveCount(1);
	await expect(roomNames(page)).toHaveText(/^#9999/);
});

// Clicking an instance opened the world with that instance somewhere down the list, or missing.
test('upstream #1661 the instance that was opened comes first, listed by VRChat or not', async ({ page }) => {
	// 1001 has the friend and most players, so it would lead the list on its own.
	await worldSays(page, { instances: [['1001~region(eu)', 30], ['9999~region(eu)', 1]] });

	await page.goto(`/world?id=${WORLD}`);
	await expect(roomNames(page).first()).toHaveText(/^#1001/);

	await page.goto(`/world?id=${encodeURIComponent(`${WORLD}:9999~region(eu)`)}`);
	await expect(roomNames(page)).toHaveCount(2);
	await expect(roomNames(page).first()).toHaveText(/^#9999/);

	await page.goto(`/world?id=${encodeURIComponent(`${WORLD}:5555~region(eu)`)}`);
	await expect(roomNames(page)).toHaveCount(3);
	await expect(roomNames(page).first()).toHaveText(/^#5555/);
});

// A description with a long line that has nowhere to break widened the world's pop-up until its
// menu was out of reach.
test("upstream #1791 a long unbroken world description wraps inside the world's pop-up", async ({ page }) => {
	const long = `${'＝'.repeat(200)}https˸⁄⁄${'a'.repeat(400)}`;
	await worldSays(page, { description: long });
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	await page.getByRole('dialog').filter({ hasText: friends.alice.name }).getByRole('button', { name: /^(E2E Lobby|wrld_e2e_lobby)/ }).first().click();

	const dialog = page.getByRole('dialog').filter({ hasText: 'a'.repeat(400) });
	const text = dialog.getByText('a'.repeat(400)).first();
	await expect(text).toBeVisible();
	const box = (await dialog.boundingBox())!;
	const textBox = (await text.boundingBox())!;
	expect(textBox.x + textBox.width).toBeLessThanOrEqual(box.x + box.width);
	// Nothing in the pop-up scrolls sideways for it.
	const overflowing = await text.evaluate((el) => {
		for (let node: HTMLElement | null = el as HTMLElement; node; node = node.parentElement) if (node.scrollWidth > node.clientWidth + 1 && node.clientWidth > 0 && getComputedStyle(node).overflowX !== 'visible') return node.className;
		return '';
	});
	expect(overflowing).toBe('');
	await expect(dialog.getByRole('button', { name: 'Manage' })).toBeInViewport();
});
