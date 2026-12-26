import type { Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test, waitForSidebar } from './fixtures';

const FIRST = 'avtr_11111111-2222-3333-4444-555555555555';
const SECOND = 'avtr_66666666-7777-8888-9999-aaaaaaaaaaaa';

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** Keeps the account's settings in the test, so the shared host's own are left alone. */
async function keepSettings(page: Page, safeAvatarId: string | null, waitForSave?: Promise<void>) {
	const saves: (string | null)[] = [];
	let kept: Record<string, unknown> | undefined;
	await page.route((url) => url.pathname === `/1/accounts/${ACCOUNT_ID}/settings`, async (route) => {
		if (route.request().method() === 'PUT') {
			await waitForSave;
			const body = route.request().postDataJSON() as Record<string, unknown>;
			// As the server does, a safe avatar left out is kept.
			kept = { safeAvatarId: kept?.safeAvatarId, ...body };
			if ('safeAvatarId' in body) saves.push(body.safeAvatarId as string | null);
		} else kept ??= { ...(await (await route.fetch()).json()), safeAvatarId };
		await route.fulfill({ json: kept });
	});
	return saves;
}

test('the Social settings set, replace and clear the safe avatar by its id', async ({ page }) => {
	const saves = await keepSettings(page, null);
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const current = page.locator('[data-slot="safe-avatar-current"]');
	await expect(current).toContainText('None (off)');
	await expect(page.getByText(/not 18\+.*can fail.*not restored automatically/)).toBeVisible();

	const id = page.getByRole('textbox', { name: 'Avatar ID' });
	await id.fill('avtr_nope');
	await expect(page.getByText('Enter a full avatar ID')).toBeVisible();
	await expect(page.getByRole('button', { name: 'Set', exact: true })).toBeDisabled();

	await id.fill(` ${FIRST} `);
	await page.getByRole('button', { name: 'Set', exact: true }).click();
	await expect(current.getByRole('link', { name: FIRST })).toBeVisible();
	await expect(id).toHaveValue('');

	await id.fill(SECOND);
	await page.getByRole('button', { name: 'Replace', exact: true }).click();
	await expect(current.getByRole('link', { name: SECOND })).toBeVisible();

	await current.getByRole('button', { name: 'Clear Safe Avatar' }).click();
	await expect(current).toContainText('None (off)');
	expect(saves).toEqual([FIRST, SECOND, null]);
});

test('a save in progress keeps the next safe avatar id being typed', async ({ page }) => {
	let finish!: () => void;
	const waiting = new Promise<void>((resolve) => { finish = resolve; });
	await keepSettings(page, null, waiting);
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const id = page.getByRole('textbox', { name: 'Avatar ID' });
	await id.fill(FIRST);
	const saving = page.waitForRequest((r) => r.method() === 'PUT' && r.url().endsWith('/settings'));
	await page.getByRole('button', { name: 'Set', exact: true }).click();
	await saving;
	await id.fill(SECOND);
	finish();
	await expect(page.getByRole('button', { name: 'Replace', exact: true })).toBeEnabled();
	await expect(id).toHaveValue(SECOND);
});

test('another setting saved on an old page keeps the safe avatar another browser chose', async ({ page, context }) => {
	const path = `/1/accounts/${ACCOUNT_ID}/settings`;
	let kept: Record<string, unknown> | undefined;
	const bodies: Record<string, unknown>[] = [];
	await context.route((url) => url.pathname === path, async (route) => {
		if (route.request().method() === 'PUT') {
			const body = route.request().postDataJSON() as Record<string, unknown>;
			bodies.push(body);
			kept = { safeAvatarId: kept?.safeAvatarId, ...body };
		} else kept ??= { ...(await (await route.fetch()).json()), safeAvatarId: FIRST };
		await route.fulfill({ json: kept });
	});
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const current = page.locator('[data-slot="safe-avatar-current"]');
	await expect(current.getByRole('link', { name: FIRST })).toBeVisible();

	kept = { ...kept, safeAvatarId: SECOND };
	await page.getByRole('tab', { name: 'Advanced', exact: true }).click();
	await page.getByRole('switch', { name: 'Force Quit VRChat on Exit' }).click();
	await expect.poll(() => bodies.length).toBe(1);
	expect(bodies[0]).not.toHaveProperty('safeAvatarId');
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	await expect(current.getByRole('link', { name: SECOND })).toBeVisible();
});

test('a safe avatar that cannot be saved says why and keeps what was typed', async ({ page }) => {
	const saves = await keepSettings(page, FIRST);
	await page.goto('/settings');
	await waitForSidebar(page);
	await page.getByRole('tab', { name: 'Social', exact: true }).click();
	const current = page.locator('[data-slot="safe-avatar-current"]');
	await expect(current.getByRole('link', { name: FIRST })).toBeVisible();
	const id = page.getByRole('textbox', { name: 'Avatar ID' });
	await id.fill(SECOND);

	// First the read before the save is refused, then the save itself.
	let refused = '';
	await page.route((url) => url.pathname === `/1/accounts/${ACCOUNT_ID}/settings`, (route) =>
		route.request().method() === refused
			? route.fulfill({ status: 500, contentType: 'application/problem+json', json: { title: `Refused ${refused}` } })
			: route.fallback());
	for (const method of ['GET', 'PUT']) {
		refused = method;
		await page.getByRole('button', { name: 'Replace', exact: true }).click();
		await expect(page.locator('[data-sonner-toast]').filter({ hasText: `Refused ${method}` })).toBeVisible();
		await expect(id).toHaveValue(SECOND);
		await expect(current.getByRole('link', { name: FIRST })).toBeVisible();
	}
	expect(saves).toEqual([]);
});

test("an avatar's menu replaces, clears and sets the safe avatar without selecting it", async ({ page }) => {
	const saves = await keepSettings(page, SECOND);
	const base = `/1/accounts/${ACCOUNT_ID}/avatars/${FIRST}`;
	const writes: string[] = [];
	page.on('request', (request) => {
		const path = new URL(request.url()).pathname;
		if (request.method() !== 'GET' && path.startsWith(base)) writes.push(path);
	});
	await page.route(`**${base}/details`, (route) => route.fulfill({ json: { avatar: { id: FIRST, name: 'Calm Avatar', tags: [], unityPackages: [] } } }));
	await page.goto(`/avatar?id=${FIRST}`);
	await waitForSidebar(page);
	const details = page.locator('[data-slot="avatar-details"]');
	const badge = details.getByText('Safe Avatar', { exact: true });
	const choose = async (name: string) => {
		await details.getByRole('button', { name: 'Manage' }).click();
		await page.getByRole('menuitem', { name, exact: true }).click();
	};

	await choose('Replace Safe Avatar with This One');
	await expect(badge).toBeVisible();
	await choose('Clear Safe Avatar');
	await expect(badge).toHaveCount(0);
	await choose('Set as Safe Avatar');
	await expect(badge).toBeVisible();
	expect(saves).toEqual([FIRST, null, FIRST]);
	expect(writes).toEqual([]);
});
