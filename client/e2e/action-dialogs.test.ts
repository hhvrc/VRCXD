import { ACCOUNT_ID, control, expect, test } from './fixtures';

// The shared confirm and prompt modals (ActionDialogs). A caller that names no title or buttons gets
// "Confirm", "Cancel" and "Confirm"; Cancel closes without running the action, and a prompt sends
// its answer trimmed and refuses an empty one.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test("declining a notification asks with the confirm dialog's own title and buttons", async ({ page }) => {
	// A sender of its own each run, so a rerun against the same host starts from one fresh row.
	const sender = `E2E Requester ${Date.now()}`;
	await control(`/notifications/friend-request?from=usr_e2e_req_${Date.now()}&name=${encodeURIComponent(sender)}`);
	const hides: string[] = [];
	page.on('request', (request) => {
		if (request.method() === 'POST' && new URL(request.url()).pathname.endsWith('/hide')) hides.push(request.url());
	});
	await page.goto('/notification');
	const row = page.locator('main').getByRole('row').filter({ hasText: sender });
	await expect(row).toBeVisible();

	await row.getByRole('button', { name: 'Decline' }).click();
	let dialog = page.getByRole('dialog', { name: 'Confirm' });
	await expect(dialog.getByText('Continue? Decline friendRequest')).toBeVisible();
	await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeVisible();
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();
	await expect(row).toBeVisible();
	expect(hides).toEqual([]);

	await row.getByRole('button', { name: 'Decline' }).click();
	dialog = page.getByRole('dialog', { name: 'Confirm' });
	await dialog.getByRole('button', { name: 'Confirm' }).click();
	await expect(dialog).toBeHidden();
	await expect.poll(() => hides.length).toBe(1);
	await expect(row).toBeHidden();
});

test('renaming an own avatar prompts, refuses an empty name and sends the trimmed one', async ({ page }) => {
	const saves: unknown[] = [];
	page.on('request', (request) => {
		if (request.method() === 'PUT' && new URL(request.url()).pathname === `/1/accounts/${ACCOUNT_ID}/avatars/avtr_e2e_mine`) saves.push(request.postDataJSON());
	});
	await page.goto('/avatar?id=avtr_e2e_mine');
	// The pop-up's own menu, not the navigation's Manage outside the page.
	const manage = page.getByRole('main').getByRole('button', { name: 'Manage' });
	const rename = async () => {
		await manage.click();
		await page.getByRole('menuitem', { name: 'Rename' }).click();
		return page.getByRole('dialog', { name: 'Rename Avatar' });
	};

	let dialog = await rename();
	await expect(dialog.getByText('Enter avatar name')).toBeVisible();
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();

	dialog = await rename();
	const box = dialog.getByRole('textbox');
	await box.fill('   ');
	await dialog.getByRole('button', { name: 'OK' }).click();
	await expect(dialog.getByText('Valid name is required')).toBeVisible();
	expect(saves).toEqual([]);

	const name = `E2E Avatar ${Date.now()}`;
	await box.fill(`  ${name}  `);
	await dialog.getByRole('button', { name: 'OK' }).click();
	await expect(dialog).toBeHidden();
	expect(saves).toEqual([{ name }]);
	await expect(page.getByText(name).first()).toBeVisible();
});

test('active and expired queue notifications each have one log deletion without declining', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/notifications`;
	const rows = ['active', 'expired'].map((id) => ({
		id, type: 'group.queueReady', version: 2, message: 'E2E queue ' + id, senderUserId: 'grp_e2e',
		createdAt: '2000-01-01T00:00:00Z', seen: true, hidden: false,
		expiresAt: id === 'expired' ? '2000-01-02T00:00:00Z' : null
	}));
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: { items: rows, totalPages: 1 } }));
	const actions: string[] = [];
	await page.route((url) => url.pathname.startsWith(base + '/active'), (route) => {
		actions.push(route.request().method() + ' ' + new URL(route.request().url()).pathname);
		return route.fulfill({ status: 204 });
	});
	await page.goto('/notification');
	const remove = (id: string) => page.getByRole('main').getByRole('row').filter({ hasText: 'E2E queue ' + id }).getByRole('button', { name: 'Delete log' });
	await expect(remove('active')).toHaveCount(1);
	await expect(remove('expired')).toHaveCount(1);
	await remove('active').click();
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
	await expect.poll(() => actions).toEqual(['DELETE ' + base + '/active']);
});

test('upstream #1977 picked notifications are deleted from the log together after one confirmation', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/notifications`;
	let rows = ['one', 'two', 'three', 'request'].map((id) => ({
		id, type: id === 'request' ? 'friendRequest' : 'group.announcement', version: 2, message: 'E2E bulk ' + id, senderUserId: 'grp_e2e',
		createdAt: '2000-01-01T00:00:00Z', seen: true, hidden: false
	}));
	await page.route((url) => url.pathname === base, (route) => route.fulfill({ json: { items: rows, totalPages: 1 } }));
	const actions: string[] = [];
	await page.route((url) => url.pathname.startsWith(base + '/') && !url.pathname.endsWith('/see-all'), (route) => {
		const id = new URL(route.request().url()).pathname.slice(base.length + 1);
		actions.push(route.request().method() + ' ' + id);
		rows = rows.filter((row) => row.id !== id);
		return route.fulfill({ status: 204 });
	});
	await page.goto('/notification');
	const main = page.getByRole('main');
	const row = (id: string) => main.getByRole('row').filter({ hasText: 'E2E bulk ' + id });
	await expect(row('request')).toBeVisible();

	// The rows a search hides are left alone, also when they were picked before it.
	await row('three').getByRole('checkbox').click();
	await main.getByPlaceholder('Search').fill('E2E bulk t');
	await expect(row('one')).toHaveCount(0);
	await main.getByPlaceholder('Search').fill('E2E bulk one');
	await expect(row('three')).toHaveCount(0);
	await main.getByRole('checkbox', { name: 'Select all listed notifications' }).click();
	await expect(main.getByText('1 selected')).toBeVisible();
	await main.getByPlaceholder('Search').fill('E2E bulk');
	await row('two').getByRole('checkbox').click();
	// A friend request can be picked to accept or decline it, but deleting never takes it.
	await row('request').getByRole('checkbox').click();
	await expect(main.getByText('3 selected')).toBeVisible();

	const remove = main.getByRole('button', { name: 'Delete selected from log' });
	await remove.click();
	await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click();
	expect(actions).toEqual([]);
	await remove.click();
	await expect(page.getByRole('dialog').getByText('Delete 2 notifications from the log?')).toBeVisible();
	await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
	await expect(row('two')).toHaveCount(0);
	expect(actions.sort()).toEqual(['DELETE one', 'DELETE two']);
	await expect(row('three')).toBeVisible();
	await expect(row('request')).toBeVisible();
	await expect(remove).toHaveCount(0);
	await expect(main.getByText('1 selected')).toBeVisible();
});

test('a switch-avatar launch asks once, closes on success and sends nothing on cancel', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_showConfirmationOnSwitchAvatar', 'true'));
	const avatar = 'avtr_11111111-1111-1111-1111-111111111111';
	const link = '/launch?command=switchavatar/' + avatar;
	let calls = 0;
	const response = Promise.withResolvers<void>();
	await page.route('**/avatars/' + avatar + '/select', async (route) => {
		calls++;
		await response.promise;
		await route.fulfill({ status: 204 });
	});
	const dialog = page.getByRole('dialog', { name: 'Confirm' });
	await page.goto(link);
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(page).not.toHaveURL(/\/launch/);
	expect(calls).toBe(0);
	await page.goto(link);
	const confirm = dialog.getByRole('button', { name: 'Confirm' });
	await confirm.evaluate((button: HTMLButtonElement) => { button.click(); button.click(); });
	await expect(confirm).toBeDisabled();
	await expect.poll(() => calls).toBe(1);
	response.resolve();
	await expect(dialog).toBeHidden();
	await expect(page).not.toHaveURL(/\/launch/);
	expect(calls).toBe(1);
});
