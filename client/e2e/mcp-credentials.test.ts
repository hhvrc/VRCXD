import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

// The credentials' REST is faked here, as the server answers it, so the browser flow is
// pinned without a server that has the MCP endpoint switched on.
test('an assistant credential is created, shown once, rotated and revoked', async ({ page }) => {
	const base = `/1/accounts/${ACCOUNT_ID}/mcp-tokens`;
	type Token = { id: string; name: string; createdAt: string; expiresAt: string };
	const voice: Token = { id: 'voice', name: 'Paired voice', createdAt: '2020-01-01T00:00:00Z', expiresAt: '2020-04-01T00:00:00Z' };
	let tokens = [voice];
	let issued = 0;
	const bodies: unknown[] = [];
	await page.route((url) => url.pathname.startsWith(base), async (route) => {
		const request = route.request();
		const path = new URL(request.url()).pathname.slice(base.length);
		if (request.method() === 'GET') return route.fulfill({ json: { enabled: false, tokens } });
		if (request.method() === 'DELETE') {
			tokens = tokens.filter((t) => `/${t.id}` !== path);
			return route.fulfill({ status: 204 });
		}
		const body = request.postDataJSON();
		bodies.push(body);
		const fresh = { createdAt: '2026-12-27T00:00:00Z', expiresAt: '2099-01-01T00:00:00Z' };
		const token: Token = path ? { ...tokens.find((t) => `/${t.id}/rotate` === path)!, ...fresh } : { id: 'hermes', name: body.name, ...fresh };
		tokens = [token, ...tokens.filter((t) => t.id !== token.id)];
		return route.fulfill({ json: { token, secret: `vrcxd_mcp_secret${++issued}` } });
	});
	await page.addInitScript(() => {
		localStorage.setItem('VRCX_onboarding_welcome_seen', 'true');
		const copied: string[] = [];
		Object.assign(window, { copied });
		navigator.clipboard.writeText = async (text: string) => void copied.push(text);
	});
	const copied = () => page.evaluate(() => (window as unknown as { copied: string[] }).copied.at(-1));

	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Integrations', exact: true }).click();
	const panel = page.getByRole('tabpanel', { name: 'Integrations', exact: true });
	await expect(panel.getByText('VRCX__MCP__ENABLED=true')).toBeVisible();
	await expect(panel.getByText('Rotate it to use it again.')).toBeVisible();
	await panel.getByRole('button', { name: 'Copy endpoint' }).click();
	await expect.poll(copied).toBe(new URL('/1/mcp', page.url()).href);

	await panel.getByRole('button', { name: 'Add for Hermes' }).click();
	await expect(panel.getByLabel('Credential name')).toHaveValue('Hermes');
	await panel.getByRole('button', { name: 'Create credential' }).click();
	const secret = page.getByRole('dialog', { name: 'Secret for Hermes' });
	await expect(secret.getByText('vrcxd_mcp_secret1', { exact: true })).toBeVisible();
	await secret.getByRole('button', { name: 'Copy secret' }).click();
	await expect.poll(copied).toBe('vrcxd_mcp_secret1');
	// A stray Escape must not lose a secret that cannot be shown again.
	await page.keyboard.press('Escape');
	await expect(secret).toBeVisible();
	await secret.getByRole('button', { name: 'Done' }).click();
	await expect(secret).toHaveCount(0);
	await expect(page.getByText('vrcxd_mcp_', { exact: false })).toHaveCount(0);
	expect(await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }, location.href]))).not.toContain('vrcxd_mcp_');

	await panel.getByRole('button', { name: 'Rotate Paired voice' }).click();
	await panel.getByLabel('Expires after', { exact: true }).click();
	await page.getByRole('option', { name: '30 days', exact: true }).click();
	await panel.getByRole('button', { name: 'Rotate credential' }).click();
	const rotated = page.getByRole('dialog', { name: 'Secret for Paired voice' });
	await expect(rotated.getByText('vrcxd_mcp_secret2', { exact: true })).toBeVisible();
	await rotated.getByRole('button', { name: 'Done' }).click();
	expect(bodies).toEqual([{ name: 'Hermes', expiresInDays: 90 }, { expiresInDays: 30 }]);

	await panel.getByRole('button', { name: 'Revoke Hermes' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Revoke', exact: true }).click();
	await expect(panel.getByRole('button', { name: 'Revoke Hermes' })).toHaveCount(0);
	await expect(panel.getByRole('button', { name: 'Revoke Paired voice' })).toBeVisible();

	await page.reload();
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Integrations', exact: true }).click();
	await expect(panel.getByRole('button', { name: 'Revoke Paired voice' })).toBeVisible();
	await expect(page.getByText('vrcxd_mcp_', { exact: false })).toHaveCount(0);
});

test('a paired voice credential persists on the API host until revoked', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
	await page.goto('/settings');
	const panel = page.getByRole('tabpanel', { name: 'Integrations', exact: true });
	async function openIntegrations() {
		await waitForSidebar(page);
		await page.getByRole('tab', { name: 'Integrations', exact: true }).click();
	}
	await openIntegrations();
	await panel.getByRole('button', { name: 'Add for paired voice' }).click();
	await panel.getByLabel('Credential name').fill('Voice host test');
	await panel.getByRole('button', { name: 'Create credential' }).click();
	const dialog = page.getByRole('dialog', { name: 'Secret for Voice host test' });
	await expect(dialog.getByText(/^vrcxd_mcp_/)).toBeVisible();
	await dialog.getByRole('button', { name: 'Done' }).click();
	await page.reload();
	await openIntegrations();
	await expect(page.getByText(/^vrcxd_mcp_/)).toHaveCount(0);
	await panel.getByRole('button', { name: 'Rotate Voice host test' }).click();
	await panel.getByRole('button', { name: 'Rotate credential' }).click();
	await expect(dialog.getByText(/^vrcxd_mcp_/)).toBeVisible();
	await dialog.getByRole('button', { name: 'Done' }).click();
	const revoke = panel.getByRole('button', { name: 'Revoke Voice host test' });
	await revoke.click();
	await page.getByRole('dialog').getByRole('button', { name: 'Revoke', exact: true }).click();
	await expect(revoke).toHaveCount(0);
});
