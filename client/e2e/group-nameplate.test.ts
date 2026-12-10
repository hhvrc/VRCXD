import { crc32, deflateSync } from 'node:zlib';
import { ACCOUNT_ID, expect, test } from './fixtures';

// Edit Group's nameplate banner (upstream 8ed59151 and 8895f06b): a picture is chosen, cropped,
// uploaded with the picked anchor, and VRChat's answer becomes the banner the dialog shows. The E2E
// host seeds a group the account owns with every permission, and VRChat's answer to the upload.
const GROUP = 'grp_e2e_mine';

/** A solid PNG, written by hand so no image package is needed. */
function png(width: number, height: number): Buffer {
	const chunk = (type: string, data: Buffer) => {
		const body = Buffer.concat([Buffer.from(type, 'ascii'), data]);
		const length = Buffer.alloc(4);
		length.writeUInt32BE(data.length);
		const crc = Buffer.alloc(4);
		crc.writeUInt32BE(crc32(body));
		return Buffer.concat([length, body, crc]);
	};
	const header = Buffer.alloc(13);
	header.writeUInt32BE(width, 0);
	header.writeUInt32BE(height, 4);
	header.set([8, 2, 0, 0, 0], 8); // 8-bit RGB
	const row = Buffer.concat([Buffer.from([0]), Buffer.alloc(width * 3, 0x80)]);
	const pixels = deflateSync(Buffer.concat(Array.from({ length: height }, () => row)));
	return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', header), chunk('IDAT', pixels), chunk('IEND', Buffer.alloc(0))]);
}

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test("a group's nameplate banner is cropped, uploaded with its anchor and shown", async ({ page }) => {
	const uploads: string[] = [];
	page.on('request', (request) => {
		if (request.method() === 'POST' && new URL(request.url()).pathname === `/1/accounts/${ACCOUNT_ID}/groups/${GROUP}/nameplate`) uploads.push(request.postData() ?? '');
	});
	await page.goto(`/group?id=${GROUP}`);
	await page.getByRole('main').getByRole('button', { name: 'Manage' }).click();
	await page.getByRole('menuitem', { name: 'Edit Group' }).click();
	const dialog = page.getByRole('dialog', { name: 'Edit Group' });
	await expect(dialog.getByText('Nameplate Banner')).toBeVisible();
	await expect(dialog.getByRole('img', { name: 'Nameplate Banner' })).toHaveCount(0);

	await dialog.getByRole('combobox').filter({ hasText: /Nameplate|Centered|anchored/i }).click();
	await page.getByRole('option', { name: 'Bottom-left anchored' }).click();

	const chooser = page.waitForEvent('filechooser');
	await dialog.getByRole('button', { name: 'Upload Image' }).click();
	await (await chooser).setFiles({ name: 'nameplate.png', mimeType: 'image/png', buffer: png(1024, 236) });
	const crop = page.getByRole('dialog', { name: 'Nameplate Banner' });
	await expect(crop).toBeVisible();
	await crop.getByRole('button', { name: 'Upload' }).click();

	await expect(page.getByText('Upload completed')).toBeVisible();
	await expect(crop).toBeHidden();
	expect(uploads).toHaveLength(1);
	expect(uploads[0]).toMatch(/name="nameplateAnchor"\r\n\r\nanchored/);
	await expect(dialog.getByRole('img', { name: 'Nameplate Banner' })).toHaveAttribute('src', /file_e2e_np/);
});
