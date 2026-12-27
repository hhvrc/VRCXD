import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures.js';

test('Voice settings opens only the local editor and keeps credentials off the web page', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Voice', exact: true }).click();
	const panel = page.getByRole('tabpanel', { name: 'Voice', exact: true });
	await expect(panel.getByText(ACCOUNT_ID, { exact: true })).toBeVisible();
	await expect(panel.getByRole('link', { name: 'Open voice settings' })).toHaveAttribute('href', 'vrcx://voice-settings');
	await expect(panel.getByRole('textbox')).toHaveCount(0);
	await expect(panel.locator('input')).toHaveCount(0);
});

test('The agent keeps calibration local and preserves OSC floats when saving', async ({ page }) => {
	const base = 'http://127.0.0.1:59121';
	const calls: string[] = [];
	let saved: unknown;
	const account = 'usr_00000000-0000-0000-0000-000000000000';
	const avatarId = 'avtr_00000000-0000-0000-0000-000000000001';
	await page.route(base + '/**', async (route) => {
		const req = route.request();
		const path = new URL(req.url()).pathname;
		if (path === '/' || path === '/settings.js') {
			return route.fulfill({ path: '../agent/src/voice/settings.' + (path === '/' ? 'html' : 'js') });
		}
		if (path !== '/action') return route.abort();
		expect(req.headers()['x-voice-session']).toBe('local-session');
		const body = req.postDataJSON();
		calls.push(body.action);
		if (body.action === 'load') {
			const presets = { night: { avatarId, values: { Glow: { float: 1 } } } };
			return route.fulfill({ json: {
				options: { worker: 'https://worker.invalid', accounts: { [account]: { presets } } },
				hasToken: true, microphones: ['Headset', 'Desk']
			} });
		}
		if (body.action === 'record') {
			return route.fulfill({ json: body.step === 3
				? { capture: { noiseFloor: 42, silenceMs: 750, threshold: 0.6 } }
				: { step: body.step + 1 } });
		}
		if (body.action === 'save') saved = body.options;
		return route.fulfill({ json: { ready: true } });
	});
	page.on('dialog', (d) => d.accept());
	await page.goto(base + '/#local-session');
	await expect(page.locator('#save')).toBeEnabled();
	expect(page.url()).toBe(base + '/');
	await page.locator('#enabled').check();
	await page.locator('#gameControl').check();
	await page.locator('#discoverNames').check();
	await page.locator('#assistant').check();
	await page.locator('#heartVoice').check();
	await page.locator('#test').click();
	await expect(page.locator('#notice')).toContainText('Connected');
	await page.locator('[data-page=input]').click();
	await page.locator('#conversation').check();
	await page.locator('#contextual').check();
	await page.locator('#mic').selectOption('Desk');
	await page.locator('#inputMode').selectOption('both');
	await page.locator('#secondMic').selectOption('Headset');
	await page.locator('#word').fill('Claude');
	await page.locator('[data-page=training]').click();
	for (let i = 0; i < 4; i++) await page.locator('#record').click();
	await expect(page.locator('#prompt')).toHaveText('Calibration complete');
	await page.locator('#save').click();
	await expect(page.locator('#state')).toHaveText('Done');
	expect(calls).toEqual(['load', 'test', 'record', 'record', 'record', 'record', 'save']);
	expect(saved).not.toHaveProperty('token');
	expect(saved).toMatchObject({
		enabled: true, gameControl: true, discoverNames: true, assistant: true, conversation: true, contextual: true, heartVoice: true, capture: { wakeModel: 'speech:Claude', microphone: 'Desk', secondMicrophone: 'Headset', inputMode: 'both', noiseFloor: 42, silenceMs: 750 },
		accounts: { [account]: { presets: { night: { avatarId, values: { Glow: { float: 1 } } } } } }
	});
});
