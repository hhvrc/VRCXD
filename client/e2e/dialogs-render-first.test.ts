import type { Page, Route } from '@playwright/test';
import { ACCOUNT_ID, API_TOKEN, expect, friends, test } from './fixtures';

const API_URL = 'http://127.0.0.1:5299';

// The world, avatar and user pop-ups show what the server has stored as soon as it is read, and
// VRChat's live answer when it comes, instead of a blank pop-up until VRChat has answered. Each test
// holds VRChat's answer back in the browser, checks the stored copy is already shown, then lets the
// answer through (renamed, so it is seen to replace the stored copy).

test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

/** Holds the answers to requests whose path ends with `suffix` until `release`; `rename` changes the JSON on the way. */
async function hold(page: Page, suffix: string, rename?: (body: Record<string, unknown>) => void) {
	let release: () => void = () => {};
	const released = new Promise<void>((resolve) => (release = resolve));
	let arrived: () => void = () => {};
	const seen = new Promise<void>((resolve) => (arrived = resolve));
	await page.route(
		(url) => url.pathname.endsWith(suffix),
		async (route: Route) => {
			arrived();
			await released;
			const response = await route.fetch();
			if (!rename) return route.fulfill({ response });
			const body = (await response.json()) as Record<string, unknown>;
			rename(body);
			return route.fulfill({ response, json: body });
		}
	);
	return { seen, release };
}

test('the world pop-up shows the stored world before VRChat answers, then the live one', async ({ page }) => {
	// The host knows the world only by its id (a stub, which waits for VRChat): read it once, as an
	// earlier open would have, so the server has it stored.
	const stored = await fetch(`${API_URL}/1/worlds/wrld_e2e_lobby?refresh=true&account=${ACCOUNT_ID}`, { headers: { VrcxToken: API_TOKEN } });
	expect(stored.ok).toBe(true);
	const live = await hold(page, '/worlds/wrld_e2e_lobby/live', (world) => (world.name = 'E2E Lobby Live'));
	await page.goto('/world?id=wrld_e2e_lobby');
	await live.seen;
	const details = page.locator('[data-slot="world-details"]');
	await expect(details.getByRole('button', { name: 'E2E Lobby', exact: true })).toBeVisible();

	live.release();
	await expect(details.getByRole('button', { name: 'E2E Lobby Live', exact: true })).toBeVisible();
});

test('the avatar pop-up shows the stored avatar before VRChat answers, then the live one', async ({ page }) => {
	// Other tests rename this avatar, so the name is read as the server has it now.
	const stored = await fetch(`${API_URL}/1/avatars/avtr_e2e_mine`, { headers: { VrcxToken: API_TOKEN } });
	const { name, isStub } = (await stored.json()) as { name: string; isStub: boolean };
	expect(isStub).toBe(false);
	const live = await hold(page, '/avatars/avtr_e2e_mine/details', (details) => {
		(details.avatar as Record<string, unknown>).name = `${name} Live`;
	});
	await page.goto('/avatar?id=avtr_e2e_mine');
	await live.seen;
	const details = page.locator('[data-slot="avatar-details"]');
	await expect(details.getByText(name, { exact: true }).first()).toBeVisible();

	live.release();
	await expect(details.getByText(`${name} Live`, { exact: true }).first()).toBeVisible();
});

test('upstream #1108 the user pop-up shows the user before its slower parts have answered', async ({ page }) => {
	// VRChat's friend status and the stored memo used to be waited for before anything showed.
	const relationship = await hold(page, `/accounts/${ACCOUNT_ID}/users/${friends.alice.id}/relationship`);
	const memo = await hold(page, `/users/${friends.alice.id}/memo`);
	await page.goto(`/user?id=${friends.alice.id}`);
	await relationship.seen;
	await memo.seen;
	const details = page.locator('[data-slot="user-details"]');
	await expect(details.getByText(friends.alice.name).first()).toBeVisible();

	relationship.release();
	memo.release();
	await page.waitForLoadState('networkidle');
	await expect(details.getByText(friends.alice.name).first()).toBeVisible();
});
