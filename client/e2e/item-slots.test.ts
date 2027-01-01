import { CONTROL_URL, ACCOUNT_ID, control, expect, test, waitForSidebar } from './fixtures';
import type { Locator, Page } from '@playwright/test';

// The Emoji Slots editor (Tools, Gallery, Emojis): VRChat's three custom emoji groups, filled by the
// browser's own drag and drop and written to VRChat's registry through the PC's agent. The E2E
// host's fake PC answers the registry reads and writes from a dictionary these tests seed and read.
const key = (index: number) => `${ACCOUNT_ID}_UI.Emojis.CustomGroup${index}`;

async function seedRegistry(name: string, value: string) {
	const response = await fetch(`${CONTROL_URL}/desktop/registry/${encodeURIComponent(name)}`, { method: 'PUT', headers: { 'content-type': 'application/json' }, body: JSON.stringify(value) });
	if (!response.ok) throw new Error(`seed ${name}: ${response.status}`);
}

async function registry(): Promise<Record<string, string>> {
	return (await fetch(`${CONTROL_URL}/desktop/registry`)).json();
}

async function openSlots(page: Page): Promise<Locator> {
	await page.goto('/tools/gallery?tab=emojis');
	await waitForSidebar(page);
	await page.getByRole('button', { name: 'Emoji Slots' }).click();
	const dialog = page.getByRole('dialog', { name: 'Emoji Slots' });
	// The items are there once the inventory was read.
	await expect(dialog.getByTestId('slot-palette-item')).toHaveCount(3);
	return dialog;
}

const paletteItem = (dialog: Locator, name: string) => dialog.locator(`[data-testid="slot-palette-item"][title="${name}"]`);
const group = (dialog: Locator, index: number) => dialog.getByTestId('slot-group').nth(index);
const slotTitles = (dialog: Locator, index: number) => group(dialog, index).getByTestId('slot').evaluateAll((slots) => slots.map((slot) => slot.getAttribute('title')));

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test.afterEach(async () => {
	await control('/desktop/disconnect');
});

test('without an agent on the PC the slots are locked and say why', async ({ page }) => {
	const dialog = await openSlots(page);
	await expect(dialog.getByText('Editing the slots needs the VRCXD agent on the PC that runs VRChat.')).toBeVisible();
	await expect(paletteItem(dialog, 'E2E Mine')).toHaveAttribute('draggable', 'false');
	await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled();
});

test('emojis are dragged onto slots, the centre and off, and saving writes the registry through the agent', async ({ page }) => {
	await control('/desktop/connect');
	// What VRChat keeps: Unity's text with its trailing NULs.
	await seedRegistry(key(0), JSON.stringify({ name: 'Faves', ids: ['inv_e2e_wave'] }) + '\0\0');
	const dialog = await openSlots(page);

	await expect(group(dialog, 0).getByRole('textbox')).toHaveValue('Faves');
	expect(await slotTitles(dialog, 0)).toEqual(['E2E Wave']);
	await expect(group(dialog, 0).getByTestId('slot-center')).toHaveText('1/9');
	await expect(group(dialog, 1).getByRole('textbox')).toHaveValue('Custom 2');
	const save = dialog.getByRole('button', { name: 'Save' });
	await expect(save).toBeDisabled();

	// Onto a group's centre: added at the end.
	await paletteItem(dialog, 'E2E Mine').dragTo(group(dialog, 1).getByTestId('slot-center'));
	expect(await slotTitles(dialog, 1)).toEqual(['E2E Mine']);
	await expect(group(dialog, 1).getByTestId('slot-center')).toHaveText('1/9');
	await expect(save).toBeEnabled();

	// Onto a slot's ring segment (the SVG path, away from the picture drawn on it): replaces it. With one
	// item the ring has two halves, Back at the top and the item's below; this point is on the lower
	// right of the ring, outside the item's picture.
	const ring = group(dialog, 0).getByTestId('slot-center').locator('..');
	const hit = await ring.evaluate((node) => {
		const box = node.getBoundingClientRect();
		return document.elementFromPoint(box.left + 199, box.top + 149)?.tagName;
	});
	expect(hit).toBe('path');
	await paletteItem(dialog, 'E2E Heart').dragTo(ring, { targetPosition: { x: 199, y: 149 } });
	expect(await slotTitles(dialog, 0)).toEqual(['E2E Heart']);

	// A slot let go of outside every group leaves its group.
	await group(dialog, 1).getByTestId('slot').dragTo(dialog.getByRole('heading', { name: 'Emoji Slots' }));
	expect(await slotTitles(dialog, 1)).toEqual([]);
	await expect(group(dialog, 1).getByTestId('slot-center')).toHaveText('0/9');

	// An item already in a group is not added to it twice.
	await paletteItem(dialog, 'E2E Wave').dragTo(group(dialog, 2).getByTestId('slot-center'));
	await paletteItem(dialog, 'E2E Wave').dragTo(group(dialog, 2).getByTestId('slot-center'));
	expect(await slotTitles(dialog, 2)).toEqual(['E2E Wave']);

	await save.click();
	await expect(dialog).toBeHidden();
	await expect(page.getByText('Emoji slots saved')).toBeVisible();
	const saved = await registry();
	expect(JSON.parse(saved[key(0)])).toEqual({ name: 'Faves', ids: ['inv_e2e_heart'] });
	expect(JSON.parse(saved[key(1)])).toEqual({ name: 'Custom 2', ids: [] });
	expect(JSON.parse(saved[key(2)])).toEqual({ name: 'Custom 3', ids: ['inv_e2e_wave'] });
});

test('while VRChat runs on the PC the slots are locked and a drag changes nothing', async ({ page }) => {
	await control('/desktop/connect');
	await control('/desktop/game?running=true');
	const dialog = await openSlots(page);

	await expect(dialog.getByText('Close VRChat to edit emoji slots.')).toBeVisible();
	await expect(paletteItem(dialog, 'E2E Mine')).toHaveAttribute('draggable', 'false');
	await expect(group(dialog, 0).getByRole('textbox')).toBeDisabled();
	await paletteItem(dialog, 'E2E Mine').dragTo(group(dialog, 0).getByTestId('slot-center'));
	expect(await slotTitles(dialog, 0)).toEqual([]);
	await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled();
	expect(Object.keys(await registry())).toEqual([]);
});
