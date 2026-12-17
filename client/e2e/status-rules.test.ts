import { expect, test } from './fixtures';

// The rule editor in the Auto Status dialog (Tools): a rule is added, the server's preview of the
// unsaved draft says whether it matches right now, and the saved rules are there after a reload.
// The seeded account is in no instance and no PC is connected, which is what the preview reports.
test('status rules are added, previewed against the server and saved', async ({ page }) => {
	const openDialog = async () => {
		// The prerendered grid moves when the signed-in friends sidebar mounts.
		// Wait for its handle before clicking a card on the right.
		await expect(page.locator('[data-pane-resizer]')).toBeVisible();
		await page.getByText('Change your status automatically').click();
		const dialog = page.getByRole('dialog', { name: 'Auto Status & Invites' });
		await expect(dialog.getByText('Status is decided by')).toBeVisible();
		return dialog;
	};
	// A first visit is greeted by the welcome, which lies over everything until it is dismissed.
	await page.goto('/tools');
	await page.getByRole('button', { name: 'Get Started' }).click();
	let dialog = await openDialog();

	// The original's settings are what the dialog shows until rules are chosen.
	await expect(dialog.getByText('Alone Status')).toBeVisible();
	await dialog.getByRole('radio', { name: 'Rules' }).click();
	await expect(dialog.getByText('Alone Status')).toBeHidden();
	await expect(dialog.getByText('Time zone')).toBeVisible();

	// A new context rule asks for being in an instance, and the account is in none.
	let context = dialog.getByTestId('status-rules-context');
	await context.getByRole('button', { name: 'Add rule' }).click();
	await expect(context.getByText('Does not match now: in an instance')).toBeVisible();

	// Turned around, it matches, and the preview names the rule that claims the status.
	await context.getByRole('combobox').filter({ hasText: 'Yes' }).click();
	await page.getByRole('option', { name: 'No', exact: true }).click();
	await expect(context.getByText('Matches now')).toBeVisible();
	const preview = dialog.getByTestId('status-rules-preview');
	await expect(preview.getByText('Do Not Disturb, from "In an instance"')).toBeVisible();
	await expect(preview.getByText('Not in an instance')).toBeVisible();

	// A time rule is listed after the context rules, which are asked first.
	const time = dialog.getByTestId('status-rules-time');
	await time.getByRole('button', { name: 'Add rule' }).click();
	await expect(time.getByText('Evenings').first()).toBeVisible();
	await time.getByRole('button', { name: 'Delete' }).click();
	await expect(time.getByText('No rules yet')).toBeVisible();

	const save = dialog.getByRole('button', { name: 'Save rules' });
	await expect(dialog.getByText('Unsaved changes')).toBeVisible();
	await save.click();
	await expect(save).toBeDisabled();
	await expect(dialog.getByText('Unsaved changes')).toBeHidden();

	// Stored on the server: a reload shows the rule again, still in rules mode.
	await page.reload();
	dialog = await openDialog();
	context = dialog.getByTestId('status-rules-context');
	await expect(context.getByText('In an instance').first()).toBeVisible();
	await expect(dialog.getByText('Alone Status')).toBeHidden();

	// Leave the shared host as it was found: no rules, and the original's settings in charge.
	await context.getByRole('button', { name: 'Delete' }).click();
	await dialog.getByRole('button', { name: 'Save rules' }).click();
	await expect(dialog.getByText('Unsaved changes')).toBeHidden();
	await dialog.getByRole('radio', { name: 'Alone / Company' }).click();
	await expect(dialog.getByText('Alone Status')).toBeVisible();
});
