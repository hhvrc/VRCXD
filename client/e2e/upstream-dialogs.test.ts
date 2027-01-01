import type { Locator, Page } from '@playwright/test';
import { ACCOUNT_ID, CONTROL_URL, control, expect, friends, test, waitForSidebar } from './fixtures';

// The user, avatar and link pop-ups, and what their menus do.
test.use({ permissions: ['clipboard-read', 'clipboard-write'] });

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const clipboard = (page: Page) => page.evaluate(() => navigator.clipboard.readText());

/** Changes one of the server's JSON answers. */
async function patched(page: Page, path: RegExp, patch: (body: Record<string, unknown>) => void) {
	await page.route(path, async (route) => {
		if (route.request().method() !== 'GET') return route.fallback();
		const response = await route.fetch();
		const body = await response.json();
		patch(body);
		await route.fulfill({ response, json: body });
	});
}

const me = new RegExp(`/1/accounts/${ACCOUNT_ID}/me$`);
const aliceProfile = new RegExp(`/1/users/${friends.alice.id}(\\?.*)?$`);

/** Opens a friend's pop-up from the Friend List, over the page as in the app. */
async function openUser(page: Page, name = friends.alice.name): Promise<Locator> {
	await page.goto('/friend-list');
	await page.getByRole('main').getByText(name).first().click();
	const popup = page.getByRole('dialog', { name: 'User details' }).filter({ hasText: name });
	await expect(popup).toBeVisible();
	return popup;
}

async function userMenu(page: Page, popup: Locator, item: string | RegExp) {
	await popup.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: item }).click();
}

// Copying a link from the Open External Link prompt needed the mouse.
test('upstream #1864 Ctrl+C in the Open External Link prompt copies the link', async ({ page, context }) => {
	const link = 'https://example.com/alice';
	await patched(page, aliceProfile, (user) => (user.bioLinks = [link]));
	const popup = await openUser(page);
	await popup.locator(`a[href="${link}"]`).click();

	const prompt = page.getByRole('dialog', { name: 'Open External Link' });
	await expect(prompt).toContainText(link);
	await page.keyboard.press('Control+c');
	await expect(prompt).toBeHidden();
	await expect(page.getByText('Link copied to clipboard!')).toBeVisible();
	expect(await clipboard(page)).toBe(link);
	expect(context.pages()).toHaveLength(1);
});

// Copy URL under an avatar did nothing at all.
test("upstream #1698 Copy URL on an avatar puts its VRChat page's address on the clipboard", async ({ page }) => {
	await page.goto('/avatar?id=avtr_e2e_mine');
	await page.getByRole('main').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Share' }).click();
	await page.getByRole('menuitem', { name: 'Copy URL' }).click();
	await expect.poll(() => clipboard(page)).toBe('https://vrchat.com/home/avatar/avtr_e2e_mine');
});

// Deleting one of your avatars closed the whole pop-up, so clearing out several meant finding the
// list again each time.
test("upstream #1669 deleting an avatar goes back to the user's pop-up it was opened from", async ({ page }) => {
	const deletes: string[] = [];
	// The shared fake keeps its avatar: the delete is answered here.
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/avatars/avtr_e2e_mine$`), async (route) => {
		if (route.request().method() !== 'DELETE') return route.fallback();
		deletes.push(route.request().url());
		await route.fulfill({ status: 204 });
	});
	// The account's own row leads the friends sidebar.
	await page.goto('/feed');
	await page.locator('[data-pane]').nth(1).getByText('E2E Tester').first().click();
	const user = page.getByRole('dialog', { name: 'User details' }).filter({ hasText: 'E2E Tester' });
	await user.getByRole('tab', { name: 'Avatars' }).click();
	await user.getByText('E2E Avatar').first().click();

	const avatar = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Select Avatar' }) });
	await avatar.getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Delete' }).click();
	await page.getByRole('dialog', { name: 'Confirm' }).getByRole('button', { name: 'Confirm' }).click();

	await expect.poll(() => deletes.length).toBe(1);
	await expect(user).toBeVisible();
	await expect(user.getByRole('tab', { name: 'Avatars' })).toBeVisible();
	await expect(avatar).toHaveCount(0);
});

// The menu's Edit Note and Memo did not respond.
test('upstream #1842 Edit Note and Memo in the user menu opens the editor and keeps the memo', async ({ page }) => {
	const memo = `E2E memo ${Date.now()}`;
	const popup = await openUser(page);
	await userMenu(page, popup, 'Edit Note And Memo');
	const editor = page.getByRole('dialog').filter({ has: page.locator('textarea') }).last();
	await editor.locator('textarea').last().fill(memo);
	await editor.getByRole('button', { name: /^(Save|Confirm|OK)$/ }).click();
	await expect(popup.getByText(memo)).toBeVisible();

	await expect((await openUser(page)).getByText(memo)).toBeVisible();
});

// A boop's emoji grid did not show which one was chosen.
test('upstream #1849 #1653 the chosen emoji is outlined in the Boop dialog', async ({ page }) => {
	await patched(page, me, (body) => Object.assign(body, { isBoopingEnabled: true, isVrcPlus: true }));
	const popup = await openUser(page);
	await userMenu(page, popup, 'Send Boop');
	const dialog = page.getByRole('dialog', { name: 'Send Boop' });
	// The account's own emoji, from the fake's inventory.
	const emojis = dialog.locator('button[aria-pressed]');
	await expect(emojis.first()).toBeVisible();
	const border = (button: Locator) => button.evaluate((el) => getComputedStyle(el).borderTopColor);
	const plain = await border(emojis.first());

	await emojis.first().click();
	await expect(emojis.first()).toHaveAttribute('aria-pressed', 'true');
	await expect.poll(() => border(emojis.first())).not.toBe(plain);
	await page.setViewportSize({ width: 640, height: 360 });
	await expect.poll(() => dialog.evaluate((el) => el.getBoundingClientRect().bottom <= innerHeight && el.scrollWidth <= el.clientWidth)).toBe(true);
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();
});

// Request Invite With Message worked once and then not again until a restart.
test('upstream #1385 Request Invite With Message can be sent again and again', async ({ page }) => {
	await page.route(/\/invite-messages\/request$/, (route) => route.fulfill({ json: [{ slot: 0, message: 'E2E may I join', updatedAt: null }] }));
	const sent: unknown[] = [];
	await page.route(/request-?invite|invite-?request/i, async (route) => {
		if (route.request().method() !== 'POST') return route.fallback();
		sent.push(route.request().url());
		await route.fulfill({ status: 204 });
	});
	const popup = await openUser(page);
	for (const times of [1, 2, 3]) {
		await userMenu(page, popup, 'Request Invite With Message');
		const list = page.getByRole('dialog', { name: 'Send Invite Request Message' }).filter({ has: page.getByRole('table') });
		await list.getByRole('cell', { name: 'E2E may I join' }).click();
		await page.getByRole('button', { name: 'Confirm' }).click();
		await expect.poll(() => sent.length).toBe(times);
		await expect(list).toBeHidden();
	}
});

// Removing a friend answered "Friendship destroyed", VRChat's own wording, which hurt when the
// friend had died or the parting was bad.
test('upstream #1538 removing a friend says plainly that they were unfriended', async ({ page }) => {
	const removed: string[] = [];
	await page.route(new RegExp(`/friends/${friends.alice.id}$`), async (route) => {
		if (route.request().method() !== 'DELETE') return route.fallback();
		removed.push(route.request().url());
		await route.fulfill({ status: 200, json: { success: { message: 'Friendship destroyed', status_code: 200 } } });
	});
	const popup = await openUser(page);
	await userMenu(page, popup, 'Unfriend');
	await page.getByRole('dialog').filter({ hasText: 'Unfriend' }).getByRole('button', { name: 'Confirm' }).click();

	await expect.poll(() => removed.length).toBe(1);
	await expect(page.getByText('Unfriended', { exact: true })).toBeVisible();
	await expect(page.getByText(/friendship destroyed/i)).toHaveCount(0);
});

// An account that had switched mutual friends off still had them asked for on every profile, and
// got VRChat's 403 as an error each time. The original hides the Mutual Friends tab then.
test("upstream #1481 an account that opted out of mutual friends does not ask for a user's", async ({ page }) => {
	await patched(page, me, (body) => (body.hasSharedConnectionsOptOut = true));
	const asked: string[] = [];
	page.on('request', (request) => {
		if (/\/mutual(s|-counts)/.test(new URL(request.url()).pathname)) asked.push(request.url());
	});
	const popup = await openUser(page);
	await page.waitForLoadState('networkidle');
	await expect(popup.getByRole('tab', { name: 'Mutual Friends' })).toHaveCount(0);
	expect(asked).toEqual([]);
});

// The bio had to be copied into a translator by hand. And translating it showed up in the Feed as
// the user having changed their bio. Later the button did nothing, as it read another bio than the
// one on the screen.
test('upstream #1548 #1558 #1956 a bio is translated on the spot, without changing the bio anywhere', async ({ page }) => {
	await page.addInitScript(() => {
		localStorage.setItem('VRCX_translationAPI', 'true');
		localStorage.setItem('VRCX_translationAPIKey', '"e2e-key"');
	});
	await patched(page, aliceProfile, (user) => (user.bio = 'Bonjour à tous'));
	const asked: string[] = [];
	await page.route('https://translation.googleapis.com/**', (route) => {
		asked.push(route.request().postDataJSON().q);
		return route.fulfill({ json: { data: { translations: [{ translatedText: 'Hello everyone' }] } } });
	});
	const writes: string[] = [];
	page.on('request', (request) => {
		const url = new URL(request.url());
		if (request.method() !== 'GET' && url.pathname.startsWith('/1/') && url.pathname !== '/1/ws') writes.push(`${request.method()} ${url.pathname}`);
	});
	const popup = await openUser(page);
	await expect(popup.locator('pre').filter({ hasText: 'Bonjour à tous' })).toBeVisible();
	await page.waitForLoadState('networkidle');
	const before = writes.length;

	await popup.getByRole('button', { name: 'Translate' }).click();
	await expect(popup.locator('pre').filter({ hasText: 'Hello everyone' })).toBeVisible();
	expect(asked).toEqual([expect.stringContaining('Bonjour à tous')]);
	await page.keyboard.press('Escape');
	await expect(popup).toBeHidden();
	expect(writes.slice(before)).toEqual([]);

	// Opened again, the bio is the user's own, and the history of it has no entry.
	await page.getByRole('main').getByText(friends.alice.name).first().click();
	await expect(popup.locator('pre').filter({ hasText: 'Bonjour à tous' })).toBeVisible();
	await page.goto('/feed');
	await page.waitForLoadState('networkidle');
	await expect(page.locator('main main')).not.toContainText('Hello everyone');
});

// The primary password was typed in the clear.
test('upstream #1614 a new primary password is typed masked', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Advanced' }).click();
	await page.getByRole('main').locator('label').filter({ hasText: /primary password/i }).getByRole('switch').click();
	const dialog = page.getByRole('dialog').filter({ has: page.locator('input') });
	await expect(dialog.locator('input')).toHaveCount(2);
	for (const input of await dialog.locator('input').all()) await expect(input).toHaveAttribute('type', 'password');
});

// A very long bio pushed everything under it far down the pop-up.
test('upstream #1158 a very long bio is held to a box of its own height', async ({ page }) => {
	await patched(page, aliceProfile, (user) => (user.bio = Array.from({ length: 200 }, (_, i) => `bio line ${i + 1}`).join('\n')));
	const popup = await openUser(page);
	const bio = popup.locator('pre').filter({ hasText: 'bio line 200' });
	await expect(bio).toBeVisible();
	const box = await bio.evaluate((el) => ({ shown: el.clientHeight, whole: el.scrollHeight }));
	expect(box.shown).toBeLessThanOrEqual(215);
	expect(box.whole).toBeGreaterThan(1000);
});

// With a comma missing from config.json the VRChat config button did nothing at all.
test('upstream #204 a config.json that is not valid JSON is said to be so', async ({ page }) => {
	await control('/desktop/connect');
	try {
		const put = await fetch(`${CONTROL_URL}/desktop/config`, { method: 'PUT', body: '{ "cache_size": 30 "fov": 60 }' });
		expect(put.status).toBe(204);
		await page.goto('/tools');
		await waitForSidebar(page);
		// The page learns of the PC a moment after the control call; until then the click only says
		// the tool needs the agent, so it is repeated.
		await expect(async () => {
			await page.getByRole('main').getByText('VRChat config.json', { exact: false }).first().click();
			await expect(page.getByText('Invalid JSON in config.json')).toBeVisible({ timeout: 1500 });
		}).toPass({ timeout: 15000 });
	} finally {
		await control('/desktop/disconnect');
	}
});
