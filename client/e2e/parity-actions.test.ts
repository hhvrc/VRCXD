import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('upstream #1974 importing and previewing custom logs keeps unrelated PC settings out of the download', async ({ page }) => {
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Advanced' }).click();
	const rule = { world: 'wrld_00000000-0000-0000-0000-000000000001', pattern: 'Round [#]', delaySeconds: 5 };
	await page.locator('#custom-logs-import').fill(JSON.stringify({ customLogs: [rule], unrelated: 'ignore this' }));
	await page.getByRole('button', { name: 'Import log rules', exact: true }).click();
	await page.locator('#custom-logs-sample').fill('Round over');
	await expect(page.getByText('Custom: Round over', { exact: true })).toBeVisible();
	const download = page.waitForEvent('download');
	await page.getByRole('button', { name: 'Download JSON', exact: true }).click();
	const file = await (await download).path();
	const { readFile } = await import('node:fs/promises');
	expect(JSON.parse(await readFile(file, 'utf8'))).toEqual({ customLogs: [rule] });
});

test('upstream #1225 clearing one copied note is separate from copying and checks the reviewed text', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/user-notes`;
	const calls: unknown[] = [];
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: [
		{ userId: 'usr_note', displayName: 'Example', note: 'Original', memo: 'Kept\nOriginal', isFriend: false },
		{ userId: 'usr_other', displayName: 'Other', note: 'Original', memo: 'Original plus more', isFriend: true }
	] }));
	await page.route((url) => url.pathname === base + '/usr_note/clear-copied', (route) => {
		calls.push(route.request().postDataJSON());
		return route.fulfill({ json: false });
	});
	await page.goto('/user-notes');
	const clear = page.getByRole('main').getByRole('button', { name: 'Clear VRChat note' });
	await expect(clear).toHaveCount(1);
	await clear.click();
	const dialog = page.getByRole('dialog');
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	expect(calls).toEqual([]);
	await clear.click();
	await dialog.getByRole('button', { name: 'Clear VRChat note' }).click();
	await expect(page.getByText(/verify the note and its copy/)).toBeVisible();
	expect(calls).toEqual([{ expectedNote: 'Original' }]);
});

test('upstream #1977 bulk group requests keep each response tied to its notification', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/notifications`;
	const rows = ['one', 'two'].map((id) => ({
		id, type: 'group.joinRequest', version: 2, message: 'E2E request ' + id, senderUserId: 'grp_e2e',
		createdAt: new Date().toISOString(), seen: true, hidden: false,
		responses: [{ type: 'accept', data: 'yes-' + id, text: 'Accept', icon: 'check' }]
	}));
	const replies: string[] = [];
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: { items: rows, totalPages: 1 } }));
	await page.route((url) => url.pathname.startsWith(base + '/') && url.pathname.endsWith('/respond'), (route) => {
		const { responseData, reportFailure } = route.request().postDataJSON();
		replies.push([new URL(route.request().url()).pathname.split('/').at(-2), responseData, reportFailure].join('/'));
		return route.fulfill({ status: 204 });
	});
	await page.goto('/notification');
	const main = page.getByRole('main');
	for (const row of rows) await main.getByRole('row').filter({ hasText: row.message }).getByRole('checkbox').click();
	await main.getByRole('button', { name: /: Accept \(2\)/ }).click();
	expect(replies).toEqual([]);
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
	await expect.poll(() => replies.slice().sort()).toEqual(['one/yes-one/true', 'two/yes-two/true']);
});

test('upstream #1977 a boop is answered from the Notifications page, and transfers and web links ask first', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/notifications`;
	const row = (id: string, fields: object) => ({ id, version: 2, message: 'E2E ' + id, createdAt: new Date().toISOString(), seen: true, hidden: false, ...fields });
	const rows = [
		row('boop', { type: 'boop', senderUserId: 'usr_e2e_boop', senderDisplayName: 'Booper', responses: [{ type: 'reply', data: '', text: 'Reply', icon: 'reply' }] }),
		row('transfer', { type: 'group.transfer', senderUserId: 'grp_e2e', responses: [{ type: 'accept', data: 'x', text: 'Take over', icon: 'check' }] }),
		row('link', { type: 'group.announcement', senderUserId: 'grp_e2e', responses: [{ type: 'link', data: 'https://example.com/e2e', text: 'Read more' }] })
	];
	const sent: string[] = [];
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: { items: rows, totalPages: 1 } }));
	await page.route((url) => url.pathname.endsWith('/boop') || url.pathname.endsWith('/respond'), (route) => {
		sent.push(new URL(route.request().url()).pathname);
		return route.fulfill({ status: 204 });
	});
	await page.goto('/notification');
	const button = (text: string, name: string) => page.getByRole('main').getByRole('row').filter({ hasText: text }).getByRole('button', { name, exact: true });

	await button('E2E boop', 'Reply').click();
	await page.getByRole('dialog', { name: 'Send Boop' }).getByRole('button', { name: 'Send', exact: true }).click();
	await expect.poll(() => sent).toEqual([`/1/accounts/${ACCOUNT_ID}/users/usr_e2e_boop/boop`]);

	await button('E2E transfer', 'Take over').click();
	await expect(page.getByRole('dialog')).toContainText('Take over');
	expect(sent).toHaveLength(1);
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
	await expect.poll(() => sent.at(-1)).toBe(`${base}/transfer/respond`);

	await button('E2E link', 'Read more').click();
	await expect(page.getByRole('dialog')).toContainText('https://example.com/e2e');
	expect(page.context().pages()).toHaveLength(1);
});
