import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

const avatars = `/1/accounts/${ACCOUNT_ID}/avatars`;
const path = `${avatars}/avtr_e2e_mine`;

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('My Avatars table edits author tags without losing the existing style or content warnings', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_MyAvatarsViewMode', '"table"'));
	await page.route(`**${path}/details`, (route) => route.fulfill({ json: { avatar: {
		id: 'avtr_e2e_mine', authorId: ACCOUNT_ID, tags: ['content_gore', 'author_tag_old'], styles: { primary: 'Anime', secondary: 'Retired' }
	} } }));
	await page.route('**/avatar-styles', (route) => route.fulfill({ json: [{ id: 'style_anime', styleName: 'Anime' }] }));
	const saves: unknown[] = [];
	await page.route(`**${path}`, (route) => {
		saves.push(route.request().postDataJSON());
		return route.fulfill({ json: {} });
	});
	await page.goto('/my-avatars');
	await waitForSidebar(page);
	const row = page.getByRole('row').filter({ hasText: 'E2E Avatar' });
	const dialog = page.getByRole('dialog', { name: 'Set Avatar Styles' });
	async function open() {
		await row.getByRole('button', { name: 'More actions' }).click();
		await page.getByRole('menuitem', { name: 'Change Styles and Author Tags' }).click();
		await expect(dialog.getByRole('textbox')).toHaveValue('old');
	}
	await open();
	await dialog.getByRole('textbox').fill('discard');
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();
	expect(saves).toEqual([]);

	await open();
	await dialog.getByRole('textbox').fill('new');
	const refreshed = page.waitForRequest((request) => {
		const url = new URL(request.url());
		return url.pathname === avatars && url.searchParams.get('refresh') === 'true';
	});
	await dialog.getByRole('button', { name: 'Save', exact: true }).click();
	await refreshed;
	expect(saves).toEqual([{ primaryStyle: 'style_anime', tags: ['content_gore', 'author_tag_new'] }]);
	await expect(dialog).toBeHidden();
});

test('My Avatars grid opens the image picker and preselects the avatar in Tools for content tags', async ({ page }) => {
	await page.goto('/my-avatars');
	await waitForSidebar(page);
	const card = page.locator('.avatar-card-wrapper').filter({ hasText: 'E2E Avatar' });
	await card.click({ button: 'right' });
	const chooser = page.waitForEvent('filechooser');
	await page.getByRole('menuitem', { name: 'Change Image' }).click();
	await (await chooser).setFiles([]);
	await expect(page.getByRole('dialog')).toHaveCount(0);

	await card.click({ button: 'right' });
	await page.getByRole('menuitem', { name: 'Change Content Tags' }).click();
	const dialog = page.getByRole('dialog', { name: 'Set Avatar Tags' });
	await expect(dialog.getByRole('button', { name: /E2E Avatar/ }).getByRole('checkbox')).toBeChecked();
});

test('a cropped image goes to the selected avatar and refreshes the collection', async ({ page }) => {
	const uploads: string[] = [];
	await page.route(`**${path}/image`, (route) => {
		uploads.push(route.request().postDataBuffer()?.toString('latin1') ?? '');
		return route.fulfill({ json: {} });
	});
	await page.goto('/my-avatars');
	await waitForSidebar(page);
	const png = await page.evaluate(() => {
		const canvas = document.createElement('canvas');
		canvas.width = 640;
		canvas.height = 480;
		canvas.getContext('2d')!.fillRect(0, 0, canvas.width, canvas.height);
		return canvas.toDataURL().split(',')[1];
	});
	await page.locator('.avatar-card-wrapper').filter({ hasText: 'E2E Avatar' }).click({ button: 'right' });
	const chooser = page.waitForEvent('filechooser');
	await page.getByRole('menuitem', { name: 'Change Image' }).click();
	await (await chooser).setFiles({ name: 'avatar.png', mimeType: 'image/png', buffer: Buffer.from(png, 'base64') });
	const crop = page.getByRole('dialog', { name: 'Change Avatar Image' });
	const refreshed = page.waitForRequest(`**${avatars}?refresh=true`);
	await crop.getByRole('button', { name: 'Upload' }).click();
	await refreshed;
	await expect(crop).toBeHidden();
	expect(uploads).toHaveLength(1);
	expect(uploads[0]).toContain('name="image"; filename="image.png"');
	expect(uploads[0]).toContain('name="imageUrl"');
});
