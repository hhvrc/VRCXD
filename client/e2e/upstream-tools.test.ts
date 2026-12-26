import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, friends, test, waitForSidebar } from './fixtures';

// The gallery, the export tools, group moderation and the status bar's zoom.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** Drops picture files made in the page onto whatever holds the text, as dragging them in would. */
async function dropPictures(page: Page, onto: string, names: string[]) {
	const data = await page.evaluateHandle(async (files) => {
		const transfer = new DataTransfer();
		for (const name of files) {
			const canvas = document.createElement('canvas');
			canvas.width = canvas.height = 64;
			canvas.getContext('2d')!.fillRect(8, 8, 48, 48);
			const blob = await new Promise<Blob>((resolve) => canvas.toBlob((b) => resolve(b!), 'image/png'));
			transfer.items.add(new File([blob], name, { type: 'image/png' }));
		}
		return transfer;
	}, names);
	await page.getByRole('tabpanel').getByRole('button', { name: onto }).first().dispatchEvent('drop', { dataTransfer: data });
}

// Sharing a few pictures meant one upload prompt per file.
test('upstream #1740 pictures dropped onto the gallery are uploaded, to the tab they were dropped on', async ({ page }) => {
	const uploads: string[] = [];
	// The upload is answered here: the fake VRChat keeps no files.
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/gallery/files(\\?.*)?$`), async (route) => {
		if (route.request().method() !== 'POST') return route.fallback();
		const body = route.request().postDataBuffer()?.toString('latin1') ?? '';
		uploads.push(/name="tag"\r\n\r\n(\w+)/.exec(body)?.[1] ?? '?');
		await route.fulfill({ json: { id: `file_e2e_${uploads.length}`, name: null, animationStyle: null, frames: null, framesOverTime: null, loopStyle: null, url: null } });
	});
	// The fake has no prints, and its 404 would take the page's one message line.
	await page.route(/\/gallery\/prints$/, (route) => route.fulfill({ json: { prints: [], favorites: [] } }));
	await page.goto('/tools/gallery');
	await page.waitForLoadState('networkidle');

	await expect(page.getByRole('tabpanel').getByRole('button', { name: 'Refresh' })).toBeVisible();
	await dropPictures(page, 'Refresh', ['one.png', 'two.png']);
	await expect.poll(() => uploads).toEqual(['gallery', 'gallery']);
	await expect(page.getByText('Upload completed')).toBeVisible();

	await page.getByRole('tab', { name: /^Icons/ }).click();
	await dropPictures(page, 'Refresh', ['icon.png']);
	await expect.poll(() => uploads).toEqual(['gallery', 'gallery', 'icon']);

	// Emojis, stickers and prints ask how first: the upload dialog opens with the dropped picture.
	await page.getByRole('tab', { name: /^Stickers/ }).click();
	await dropPictures(page, 'Refresh', ['sticker.png']);
	await expect(page.getByRole('dialog', { name: 'Upload Sticker' }).locator('img[src^="blob:"]')).toBeVisible();
});

test('upstream #80 Export Friends List quotes names and keeps one CSV row per friend', async ({ page }) => {
	await page.route(/\/tools\/friends$/, (route) => route.fulfill({ json: [
		{ userId: friends.alice.id, displayName: 'A, B', memo: 'line one\nline two' },
		{ userId: friends.bob.id, displayName: friends.bob.name, memo: null }
	] }));
	await page.goto('/tools');
	await waitForSidebar(page);
	await page.getByRole('button', { name: /Export Friends List/ }).click();
	const dialog = page.getByRole('dialog', { name: 'Export Friends List' });
	await expect(dialog.locator('textarea:visible')).toHaveValue([
		'UserID,DisplayName,Memo',
		`${friends.alice.id},"A, B",line one line two`,
		`${friends.bob.id},${friends.bob.name},`
	].join('\n'));
});

// Export Own Avatars gave the header line and nothing under it.
test('upstream #205 #1800 #1817 Export Own Avatars lists the avatars the account uploaded', async ({ page }) => {
	await page.goto('/tools');
	await waitForSidebar(page);
	await page.getByRole('button', { name: /Export Own Avatars/ }).click();
	const dialog = page.getByRole('dialog', { name: 'Export Own Avatars' });
	await expect(dialog.locator('textarea')).toHaveValue(/^AvatarID,AvatarName\n"?avtr_e2e_mine"?,"?E2E Avatar/);
});

// Opening Discord Names answered with an error that nothing on the screen could clear.
test('upstream #146 #620 #1941 Discord Names lists what statuses and bios say, loading the missing bios on request', async ({ page }) => {
	await page.route(/\/tools\/friends$/, async (route) => {
		const response = await route.fetch();
		const rows = (await response.json()) as { userId: string; statusDescription?: string; bio?: string | null }[];
		for (const row of rows) {
			row.bio = row.userId === friends.bob.id ? null : '';
			if (row.userId === friends.alice.id) row.statusDescription = 'discord: alice_e2e';
		}
		await route.fulfill({ response, json: rows });
	});
	await page.route(new RegExp(`/1/users/${friends.bob.id}\\?`), async (route) => {
		const response = await route.fetch();
		await route.fulfill({ response, json: { ...(await response.json()), bio: 'Discord: bob_e2e' } });
	});
	await page.goto('/tools');
	await waitForSidebar(page);
	await page.getByRole('button', { name: /Discord Names/ }).click();
	const dialog = page.getByRole('dialog', { name: 'Discord Names' });
	await expect(dialog.locator('textarea')).toHaveValue(/alice_e2e/);
	await expect(dialog.locator('p.text-destructive')).toHaveCount(0);

	await expect(dialog.getByText('1 friends have not had their profile loaded yet')).toBeVisible();
	await dialog.getByRole('button', { name: 'Load' }).click();
	await expect(dialog.locator('textarea')).toHaveValue(/bob_e2e/);
	await expect(dialog.getByText('0 friends have not had their profile loaded yet')).toBeVisible();
});

// A group's ban list could not be taken out of the app, or brought into another group.
test('upstream #1675 #1580 a ban list is exported as CSV and imported again from it', async ({ page }) => {
	const banned = [
		{ userId: 'usr_00000000-0000-4000-8000-000000000001', user: { displayName: 'E2E Banned One' } },
		{ userId: 'usr_00000000-0000-4000-8000-000000000002', user: { displayName: 'E2E Banned Two' } }
	];
	await page.route(/\/groups\/grp_e2e_mine\/bans\?/, (route) => route.fulfill({ json: banned }));
	const posted: string[] = [];
	await page.route(/\/groups\/grp_e2e_mine\/bans\/usr_/, async (route) => {
		posted.push(new URL(route.request().url()).pathname.split('/').pop()!);
		await route.fulfill({ status: 204 });
	});
	await page.goto('/group?id=grp_e2e_mine');
	await page.getByRole('main').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Moderation Tools' }).click();
	const tool = page.getByRole('dialog').filter({ has: page.getByRole('tab', { name: 'Bans' }) });
	await page.setViewportSize({ width: 1100, height: 540 });
	const lastAction = tool.locator('aside button').last();
	await lastAction.scrollIntoViewIfNeeded();
	await expect(lastAction).toBeInViewport({ ratio: 0.99 });
	await tool.getByRole('tab', { name: 'Bans' }).click();
	await tool.getByRole('button', { name: 'Refresh' }).click();
	await expect(tool.getByText('E2E Banned Two')).toBeVisible();

	await tool.getByRole('button', { name: 'Export Bans' }).click();
	const csv = await page.getByRole('dialog', { name: 'Export Bans' }).locator('textarea').inputValue();
	for (const row of banned) expect(csv).toContain(row.userId);
	expect(csv).toContain('E2E Banned One');
	await page.keyboard.press('Escape');

	await tool.getByRole('button', { name: 'Import Bans' }).click();
	const importer = page.getByRole('dialog', { name: 'Import Bans' });
	await importer.locator('textarea').first().fill(csv);
	await importer.getByRole('button', { name: /^(Import|Ban|Confirm)/ }).click();
	await expect(importer.getByText('Done. Banned 2/2 users.')).toBeVisible();
	expect(posted).toEqual(banned.map((row) => row.userId));
});

// A zoom typed into the status bar did nothing, and the number shown lagged behind the zoom.
test("upstream #1748 a zoom typed into the status bar applies on Enter and is what it then shows", async ({ page }) => {
	await page.goto('/feed');
	const zoom = page.getByRole('button', { name: /^Zoom/ });
	await expect(zoom).toContainText('100%');
	await zoom.click();
	const field = page.getByRole('textbox', { name: 'Zoom' });
	await field.fill('130');
	await field.press('Enter');
	await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--app-zoom').trim())).toBe('1.3');

	await page.getByRole('main').last().click();
	await expect(zoom).toContainText('130%');
});
