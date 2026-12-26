import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

// Changes ported from upstream that only show in a browser.

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** The own-profile answer as VRChat would give it for a verified account, changed by a save. */
async function verified(page: Page, ageVerified: boolean, shown = '18+') {
	const saves: unknown[] = [];
	let status = shown;
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/me(/options)?(\\?.*)?$`), async (route) => {
		const request = route.request();
		if (request.method() === 'PUT') {
			saves.push(request.postDataJSON());
			status = request.postDataJSON().ageVerificationStatus;
		}
		const response = await route.fetch(request.method() === 'PUT' ? { method: 'GET', url: request.url().replace('/options', ''), postData: '' } : {});
		await route.fulfill({ response, json: { ...(await response.json()), ageVerified, ageVerificationStatus: status } });
	});
	return saves;
}

const ownProfile = (page: Page) => page.getByRole('main');

test('upstream #1981 a verified account chooses whether its age verification is shown', async ({ page }) => {
	const saves = await verified(page, true);
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	const toggle = ownProfile(page).getByRole('button', { name: /Display Age Verification/ });

	await expect(toggle).toContainText('Enabled');
	await toggle.click();
	await page.getByRole('dialog', { name: 'Confirm' }).getByRole('button', { name: /confirm/i }).click();
	await expect(toggle).toContainText('Disabled');
	expect(saves).toEqual([{ ageVerificationStatus: 'hidden' }]);
});

test('upstream #1981 a verified account that hid its age verification turns it back on', async ({ page }) => {
	const saves = await verified(page, true, 'hidden');
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	const toggle = ownProfile(page).getByRole('button', { name: /Display Age Verification/ });

	await expect(toggle).toContainText('Disabled');
	await toggle.click();
	await page.getByRole('dialog', { name: 'Confirm' }).getByRole('button', { name: /confirm/i }).click();
	await expect(toggle).toContainText('Enabled');
	expect(saves).toEqual([{ ageVerificationStatus: '18+' }]);
});

test('an account VRChat has not verified has no age verification to show', async ({ page }) => {
	await verified(page, false);
	await page.goto(`/user?id=${ACCOUNT_ID}`);
	await expect(ownProfile(page).getByRole('button', { name: /Avatar Cloning/ })).toBeVisible();
	await expect(ownProfile(page).getByRole('button', { name: /Display Age Verification/ })).toHaveCount(0);
});

test('the nav has the original entry height and collapsed width', async ({ page }) => {
	await page.goto('/feed');
	const nav = page.locator('a[data-sidebar="menu-button"][href="/feed"]');
	await expect(nav).toBeVisible();
	await expect.poll(async () => (await nav.boundingBox())?.height).toBe(36);
	await page.locator('[data-slot="sidebar-trigger"]').click();
	await expect.poll(async () => (await nav.boundingBox())?.width).toBe(36);
	await expect.poll(async () => (await page.locator('[data-slot="sidebar-container"]').boundingBox())?.width).toBe(44);
});

test('the notification alarm has its own group, between desktop notifications and text to speech', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Notifications' }).click();
	const headings = page.getByRole('main').getByRole('heading');
	await expect(headings.filter({ hasText: 'Text-To-Speech' })).toBeVisible();
	const texts = (await headings.allInnerTexts()).map((text) => text.trim());
	const alarm = texts.indexOf('Notification Alarm');
	expect(alarm).toBeGreaterThan(texts.indexOf('Desktop Notifications'));
	expect(alarm).toBeLessThan(texts.indexOf('Text-To-Speech'));
});

test('upstream #1930 a favorite group override applies only to the selected channel', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Notifications' }).click();
	await page.getByRole('button', { name: 'Notification Filters', exact: true }).click();
	const dialog = page.getByRole('dialog', { name: 'Notification Filters' });
	const separate = dialog.getByRole('switch', { name: 'Separate Favorite Groups' });
	await expect(separate).not.toBeChecked();
	const saved = page.waitForResponse((r) => r.url().endsWith('/notification-settings') && r.request().method() === 'PUT');
	await separate.click();
	const response = await saved;
	expect(response.ok()).toBe(true);
	expect((await response.json()).settings.favoriteGroups.desktop).toBeInstanceOf(Array);
	await expect(separate).toBeChecked();
	await dialog.getByText('Browser', { exact: true }).click();
	await expect(separate).not.toBeChecked();
	await dialog.getByText('Desktop', { exact: true }).click();
	await expect(separate).toBeChecked();
	const restored = page.waitForResponse((r) => r.url().endsWith('/notification-settings') && r.request().method() === 'PUT');
	await separate.click();
	expect((await restored).ok()).toBe(true);
});

// A system with many speech packs used to put the last voice beyond the viewport.
test('upstream #281 #1381 a long TTS menu lets the last installed voice be selected', async ({ page }) => {
	await page.setViewportSize({ width: 1000, height: 620 });
	await page.addInitScript(() => {
		window.speechSynthesis.getVoices = () => Array.from({ length: 80 }, (_, i) => ({ name: 'Voice ' + i } as SpeechSynthesisVoice));
		window.speechSynthesis.speak = () => {};
	});
	await page.route('**/notification-settings', async (route) => {
		const response = await route.fetch();
		const view = await response.json();
		view.settings.notificationTts = 'Always';
		view.stored = true;
		await route.fulfill({ response, json: view });
	});
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Notifications' }).click();
	const menu = page.getByRole('combobox').filter({ hasText: /^Voice / });
	await menu.click();
	await page.keyboard.press('End');
	const last = page.getByRole('option', { name: 'Voice 79', exact: true });
	await expect(last).toBeInViewport();
	const saved = page.waitForResponse((r) => r.request().method() === 'PUT' && r.url().includes('/notification-settings'));
	await last.click();
	expect((await saved).request().postDataJSON().desktopVoice).toBe('Voice 79');
	await expect(menu).toContainText('Voice 79');
});

test('desktop alarm audio leaves the browser only on request and can be removed', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Notifications' }).click();
	const wav = Buffer.alloc(44 + 3200);
	wav.write('RIFF');
	wav.writeUInt32LE(wav.length - 8, 4);
	wav.write('WAVEfmt ', 8);
	wav.writeUInt32LE(16, 16);
	wav.writeUInt16LE(1, 20);
	wav.writeUInt16LE(1, 22);
	wav.writeUInt32LE(16000, 24);
	wav.writeUInt32LE(32000, 28);
	wav.writeUInt16LE(2, 32);
	wav.writeUInt16LE(16, 34);
	wav.write('data', 36);
	wav.writeUInt32LE(3200, 40);
	const save = () => page.waitForResponse((r) => r.url().includes('/notification-settings') && r.request().method() === 'PUT');
	const selected = save();
	await page.locator('input[type=file][accept*=".wav"]').setInputFiles({ name: 'ring.wav', mimeType: 'audio/wav', buffer: wav });
	expect((await selected).request().postDataJSON().desktopAlarmPcm).toBe('');
	const copied = save();
	await page.getByRole('button', { name: 'Copy to server' }).click();
	const response = await copied;
	expect(Buffer.from(response.request().postDataJSON().desktopAlarmPcm, 'base64').length).toBe(3200);
	expect((await response.json()).settings.hasDesktopAlarm).toBe(true);
	const removed = save();
	await page.getByRole('button', { name: 'Remove server copy' }).click();
	expect((await (await removed).json()).settings.hasDesktopAlarm).toBe(false);
	await expect(page.getByRole('button', { name: 'Copy to server' })).toBeEnabled();
});

/** The lobby world as its author's pop-up shows it, with tags and a disclosure already set. */
async function ownWorld(page: Page) {
	const saves: Record<string, unknown>[] = [];
	await page.route(
		(url) => /\/worlds\/wrld_e2e_lobby(\/live)?$/.test(url.pathname),
		async (route) => {
			const request = route.request();
			if (request.method() === 'PUT') {
				saves.push(request.postDataJSON());
				return route.fulfill({ json: {} });
			}
			// Saving immediately refreshes the world. Answer both reads directly so
			// teardown cannot dispose a route.fetch response while JSON is being read.
			return route.fulfill({ json: {
				id: 'wrld_e2e_lobby', name: 'E2E Lobby', authorId: ACCOUNT_ID,
				tags: ['author_tag_cozy', 'ai_assets'], aiDisclosure: 'Textures by a model'
			} });
		}
	);
	return saves;
}

test('the world tags dialog shows what the world has and saves the AI boxes and a changed disclosure', async ({ page }) => {
	const saves = await ownWorld(page);
	await page.goto('/world?id=wrld_e2e_lobby');
	await page.locator('[data-slot="world-details"]').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Change Content Warnings, Settings and Tags' }).click();
	const dialog = page.getByRole('dialog');

	await expect(dialog.getByLabel('AI Disclosure')).toHaveValue('Textures by a model');
	const assets = dialog.locator('label').filter({ hasText: /Assets/ }).getByRole('checkbox');
	const code = dialog.locator('label').filter({ hasText: /Code/ }).getByRole('checkbox');
	await expect(assets).toBeChecked();
	await expect(code).not.toBeChecked();

	await code.click();
	await dialog.getByLabel('AI Disclosure').fill('Textures and scripts by a model');
	await dialog.getByRole('button', { name: 'Save' }).click();
	await expect.poll(() => saves.length).toBe(1);
	expect(saves[0].tags).toEqual(expect.arrayContaining(['ai_assets', 'ai_code', 'author_tag_cozy']));
	expect(saves[0].aiDisclosure).toBe('Textures and scripts by a model');
});

test('saving the world tags dialog without touching the disclosure does not send it', async ({ page }) => {
	const saves = await ownWorld(page);
	await page.goto('/world?id=wrld_e2e_lobby');
	await page.locator('[data-slot="world-details"]').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Change Content Warnings, Settings and Tags' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
	await expect.poll(() => saves.length).toBe(1);
	expect(saves[0]).not.toHaveProperty('aiDisclosure');
});

test('upstream #1984 friend request filters preserve the visit threshold when current instance filtering is enabled', async ({ page }) => {
	const path = `/1/accounts/${ACCOUNT_ID}/settings`;
	const saves: Record<string, unknown>[] = [];
	await page.route((url) => url.pathname === path, async (route) => {
		if (route.request().method() !== 'PUT') return route.continue();
		const body = route.request().postDataJSON();
		saves.push(body);
		await route.fulfill({ json: body });
	});
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const current = page.getByRole('switch', { name: 'Only keep requests from players in your current instance' });
	await expect(current).toBeDisabled();
	await page.getByRole('switch', { name: 'Auto-decline Spam Friend Requests' }).click();
	await page.getByRole('switch', { name: 'Ignore brief visits when filtering friend requests' }).click();
	const minutes = page.getByRole('spinbutton', { name: 'Minimum time together in minutes' });
	await expect(minutes).toHaveValue('1');
	await minutes.fill('5');
	await minutes.blur();
	await current.click();
	await expect.poll(() => saves.at(-1)).toMatchObject({
		autoDeclineFriendRequests: true, autoDeclineBriefVisits: true, autoDeclineVisitMinutes: 5, autoDeclineOutsideInstance: true
	});
});

test('upstream #1984 friend request sender filters are off until set and save what is entered', async ({ page }) => {
	const path = `/1/accounts/${ACCOUNT_ID}/settings`;
	const saves: Record<string, unknown>[] = [];
	await page.route((url) => url.pathname === path, async (route) => {
		if (route.request().method() !== 'PUT') return route.continue();
		const body = route.request().postDataJSON();
		saves.push(body);
		await route.fulfill({ json: body });
	});
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const age = page.getByRole('spinbutton', { name: 'Minimum account age in days' });
	await expect(page.getByRole('switch', { name: 'Auto-decline Spam Friend Requests' })).toBeVisible();
	await expect(age).toHaveCount(0);
	await page.getByRole('switch', { name: 'Auto-decline Spam Friend Requests' }).click();
	await expect(age).toHaveValue('0');
	await expect.poll(() => saves.at(-1)).toMatchObject({ autoDeclineMinAccountAgeDays: 0, autoDeclineMinTrustLevel: 'Off', autoDeclineKeywords: [] });

	await age.fill('30');
	await age.blur();
	await page.getByRole('combobox', { name: 'Minimum trust rank' }).click();
	await page.getByRole('option', { name: 'Known User', exact: true }).click();
	const words = page.getByRole('textbox', { name: 'Blocked words in bio or pronouns' });
	await words.fill('free nitro\n\n crypto ');
	await words.blur();
	await expect.poll(() => saves.at(-1)).toMatchObject({
		autoDeclineMinAccountAgeDays: 30, autoDeclineMinTrustLevel: 'Known User', autoDeclineKeywords: ['free nitro', 'crypto']
	});
});
