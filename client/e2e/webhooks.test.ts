import { expect, test, waitForSidebar } from './fixtures';

test('two saved receivers keep separate filters, masked addresses and test controls', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.goto('/settings');
	await waitForSidebar(page);
	const button = (name: string) => page.getByRole('button', { name, exact: true });
	const toggle = (name: string) => page.getByRole('switch', { name, exact: true });
	for (const name of ['Operations', 'Friends']) {
		await button('Add webhook').click();
		await expect(toggle('Enable delivery')).not.toBeChecked();
		await expect(toggle('Notifications')).not.toBeChecked();
		await page.getByLabel('Destination name', { exact: true }).fill(name);
		await page.getByLabel('Webhook address', { exact: true }).fill('https://' + name.toLowerCase() + '.test/secret-receiver-token');
		if (name === 'Friends') {
			await toggle('Notifications').click();
			await toggle('Only send selected event kinds').click();
			await page.getByRole('checkbox', { name: 'Miscellaneous Events' }).check();
			await toggle('Enable delivery').click();
		}
		await button('Save').click();
		await expect(page.getByText(name.toLowerCase() + '.test/...oken', { exact: false })).toBeVisible();
	}
	await page.reload();
	await waitForSidebar(page);
	await expect(button('Send test')).toHaveCount(2);
	const edit = button('Edit');
	await edit.first().click();
	await expect(page.getByLabel('Webhook address', { exact: true })).toHaveValue('friends.test/...oken');
	await expect(page.getByRole('checkbox', { name: 'Miscellaneous Events' })).toBeChecked();
	await page.getByLabel('Destination name', { exact: true }).fill('Friends only');
	await button('Save').click();
	await expect(page.getByText('Friends only', { exact: true })).toBeVisible();
	await page.getByRole('tab', { name: 'Notifications', exact: true }).click();
	await button('Send Test Notification').click();
	const confirmation = page.getByText(/This test will also send/);
	await expect(confirmation).toContainText('Friends only');
	await expect(confirmation).not.toContainText('Operations');
	await button('Cancel').click();
	await button('Send Test Notification').click();
	await page.getByRole('dialog').getByRole('button', { name: 'Send test' }).click();
	await expect(page.getByRole('dialog')).toHaveCount(0);
	await page.getByRole('tab', { name: 'System', exact: true }).click();
	for (const name of ['Friends only', 'Operations']) {
		await button('Remove').first().click();
		await expect(page.getByText('Remove ' + name + ' (', { exact: false })).toBeVisible();
		await page.getByRole('dialog').getByRole('button', { name: 'Remove' }).click();
		await expect(page.getByRole('dialog')).toHaveCount(0);
		await expect(page.getByText(name, { exact: true })).toHaveCount(0);
	}
});
