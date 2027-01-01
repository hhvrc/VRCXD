import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

// The server only passes on what a PC with VRChat reports, so the PC is played here: a change posted
// to voice-controls is in the next snapshot, with the linked switches the agent sets along with it.

const base = `**/1/accounts/${ACCOUNT_ID}`;
const avatarId = 'avtr_e2e_mine';
type Value = boolean | number;
type Edit = { avatarId: string; key: string; aliases: string[]; inverted: boolean | null; links: string[] };

async function playPc(page: Page) {
	const values: Record<string, Value> = { Hat: false, HideEars: false, Glow: 0.25, Hair: 1 };
	const kinds: Record<string, string> = { Hat: 'bool', HideEars: 'bool', Glow: 'float', Hair: 'int' };
	const labels: Record<string, string> = { Hat: 'Hat', HideEars: 'Ears', Glow: 'Glow', Hair: 'Hair style' };
	let profile = { revision: 2, avatars: {}, presets: {} as Record<string, unknown>, phrases: {}, preferences: {}, matches: [{ phrase: 'mine', avatarId, parameter: null, confirmations: 1 }], controls: [] as Edit[] };
	const sent: unknown[] = [];
	await page.route(`${base}/voice-controls`, (route) => {
		if (route.request().method() === 'POST') {
			const body = route.request().postDataJSON() as { values: Record<string, Value> };
			sent.push(body);
			for (const [key, value] of Object.entries(body.values)) {
				values[key] = value;
				for (const link of profile.controls.find((c) => c.key === key)?.links ?? []) values[link] = value;
			}
			return route.fulfill({ status: 204 });
		}
		return route.fulfill({ json: {
			avatarId,
			controls: Object.keys(values).map((key) => ({ key, label: labels[key], menu: key === 'Glow' ? 'Lights' : 'Clothes', kind: kinds[key], aliases: [], value: values[key], inverted: key === 'HideEars' })),
			diagnostics: [{ at: '2026-01-01T12:00:00Z', stage: 'editor', message: 'Change verified' }]
		} });
	});
	await page.route(`${base}/voice-profile**`, (route) => {
		if (route.request().method() === 'POST') profile = { ...route.request().postDataJSON(), revision: profile.revision + 1 };
		return route.fulfill({ json: profile });
	});
	return { values, sent, saved: () => profile };
}

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('My Avatars leads to the live controls, which set the game and find what is used there', async ({ page }) => {
	const pc = await playPc(page);
	await page.goto('/my-avatars');
	await waitForSidebar(page);
	await page.getByRole('link', { name: 'Live controls' }).click();
	await expect(page.getByTestId('controls-live')).toHaveText('Live');
	await expect(page.getByText('E2E Avatar')).toBeVisible();
	await expect(page.getByTestId('control-diagnostics')).toContainText('Change verified');

	// The names keep their room beside the wider controls.
	for (const name of ['Hair style', 'Glow']) await expect(page.getByText(name, { exact: true })).toBeVisible();

	// False is what shows the ears, so the switch is on and turning it off sends true.
	const ears = page.getByRole('switch', { name: 'Ears' });
	await expect(ears).toBeChecked();
	await ears.click();
	await expect(ears).not.toBeChecked();
	await expect.poll(() => pc.sent).toEqual([{ avatarId, values: { HideEars: true } }]);

	await page.getByRole('button', { name: 'Hair style: 3' }).click();
	await expect.poll(() => pc.values.Hair).toBe(3);
	await page.getByRole('slider', { name: 'Glow' }).press('ArrowRight');
	await expect.poll(() => pc.values.Glow).toBeCloseTo(0.26);

	await page.getByRole('button', { name: 'Find in game' }).click();
	const picked = page.getByTestId('picked-controls');
	await expect(picked.getByText('Waiting for a change')).toBeVisible();
	pc.values.Hat = true;
	await expect(picked.getByRole('switch', { name: 'Hat' })).toBeChecked();
	await expect(picked.locator('[data-control]')).toHaveCount(1);
});

test('names, direction and links are saved, and a preset brings the look back', async ({ page }) => {
	const pc = await playPc(page);
	await page.goto('/my-avatars/controls');
	await waitForSidebar(page);
	await page.getByRole('button', { name: 'Edit Hat' }).click();
	const edit = page.getByRole('dialog', { name: 'Edit control' });
	await edit.getByRole('textbox', { name: 'Other names' }).fill('ears');
	await edit.getByRole('textbox', { name: 'Other names' }).press('Enter');
	await expect(edit.getByRole('alert')).toContainText('already has the name');
	await edit.getByRole('textbox', { name: 'Other names' }).fill('cap');
	await edit.getByRole('textbox', { name: 'Other names' }).press('Enter');
	await edit.getByRole('radio', { name: 'Normal' }).click();
	await edit.getByRole('button', { name: 'Choose switches' }).click();
	await page.getByRole('button', { name: 'Ears', exact: true }).click();
	await page.keyboard.press('Escape');
	await edit.getByRole('button', { name: 'Save', exact: true }).click();
	await expect(edit).toBeHidden();
	expect(pc.saved().controls).toEqual([{ avatarId, key: 'Hat', aliases: ['cap'], inverted: false, links: ['HideEars'] }]);
	expect(pc.saved().matches).toHaveLength(1);

	await page.getByRole('button', { name: 'New preset' }).click();
	const preset = page.getByRole('dialog', { name: 'New preset' });
	await preset.getByRole('textbox', { name: 'Name' }).fill('cozy');
	await preset.getByRole('checkbox', { name: 'Lights' }).click();
	await preset.getByRole('button', { name: 'Save', exact: true }).click();
	await expect(preset).toBeHidden();
	expect(pc.saved().presets).toEqual({ cozy: { avatarId, values: { Hat: false, HideEars: false, Hair: 1 } } });

	// The page sends the switch alone; the agent sets the linked one.
	await page.getByRole('switch', { name: 'Hat' }).click();
	await expect.poll(() => pc.values.HideEars).toBe(true);
	expect(pc.sent).toEqual([{ avatarId, values: { Hat: true } }]);
	await page.getByRole('button', { name: 'Apply cozy' }).click();
	await expect(page.getByText('Applied “cozy”.')).toBeVisible();
	expect(pc.values).toMatchObject({ Hat: false, HideEars: false, Hair: 1 });

	await page.getByRole('button', { name: 'Delete cozy' }).click();
	await page.getByRole('dialog', { name: 'Delete preset?' }).getByRole('button', { name: 'Delete' }).click();
	await expect(page.getByRole('button', { name: 'Apply cozy' })).toHaveCount(0);
	expect(pc.saved().presets).toEqual({});
});
