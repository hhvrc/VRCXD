import { expect, friends, test } from './fixtures';

// The friend list's search box is the shared ClearableInput: typing narrows the list once the
// search applies, and its x empties the box and brings every friend back.
test("the friend list's search narrows the list and its x brings everyone back", async ({ page }) => {
	// Keep the first-visit welcome from opening over the Clear button.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.goto('/friend-list');
	const list = page.locator('main');
	for (const friend of Object.values(friends)) {
		await expect(list.getByText(friend.name)).toBeVisible();
	}

	const box = list.getByPlaceholder('Search');
	await box.fill(friends.alice.name);
	await expect(list.getByText(friends.bob.name)).toBeHidden();
	await expect(list.getByText(friends.alice.name)).toBeVisible();

	await list.getByRole('button', { name: 'Clear' }).click();
	await expect(box).toHaveValue('');
	for (const friend of Object.values(friends)) {
		await expect(list.getByText(friend.name)).toBeVisible();
	}
	await expect(list.getByRole('button', { name: 'Clear' })).toHaveCount(0);
});
