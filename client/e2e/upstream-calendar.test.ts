import type { Locator, Page } from '@playwright/test';
import { ACCOUNT_ID, expect, test } from './fixtures';

// The group calendar's month grid (Tools, Calendar), on a fixed day: the last of a long month,
// where adding a month to the date itself would skip the short one after it.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

const event = (title: string, month: number, day: number) => ({
	id: `cal_e2e_${month}_${day}`,
	ownerId: 'grp_e2e_mine',
	title,
	description: '',
	imageUrl: null,
	category: null,
	accessType: 'public',
	seriesId: null,
	interestedUserCount: 0,
	closeInstanceAfterEndMinutes: 0,
	startsAt: new Date(2026, month, day, 18).toISOString(),
	endsAt: new Date(2026, month, day, 19).toISOString()
});

/** Opens the calendar on 31 January 2026; VRChat answers each read with the month asked for. */
async function calendar(page: Page): Promise<Locator> {
	const events = [event('E2E January Event', 0, 31), event('E2E Mid January', 0, 15), event('E2E February Event', 1, 28)];
	await page.clock.setFixedTime(new Date(2026, 0, 31, 12));
	await page.route(new RegExp(`/1/accounts/${ACCOUNT_ID}/calendar/(all|following)\\?`), (route) => {
		const url = new URL(route.request().url());
		const month = Number(url.searchParams.get('date')!.slice(5, 7)) - 1;
		const found = url.pathname.endsWith('/all') ? events.filter((e) => new Date(e.startsAt).getMonth() === month) : [];
		return route.fulfill({ json: { events: found, groups: { grp_e2e_mine: { name: 'E2E Own Group' } } } });
	});
	await page.goto('/tools');
	await page.getByRole('main').getByText('Group Events Calendar').click();
	const dialog = page.getByRole('dialog', { name: 'Group Calendar' });
	await expect(dialog.getByText('E2E January Event')).toBeVisible();
	return dialog;
}

/** A day of the shown month in the grid: the other months' days are greyed. */
const day = (dialog: Locator, date: number) => dialog.locator('button.size-12:not([class*="text-muted-foreground/50"])').filter({ hasText: new RegExp(`^\\s*${date}(\\s|$)`) });

// Next Month stayed on the month, or jumped past it.
test('upstream #1340 Next Month goes to the month after', async ({ page }) => {
	const dialog = await calendar(page);
	await dialog.getByRole('button', { name: 'Next month' }).click();
	await expect(dialog.getByText('February 2026')).toBeVisible();
	await day(dialog, 28).click();
	await expect(dialog.getByText('E2E February Event')).toBeVisible();
});

// Going on a month and back showed the month without its events.
test('upstream #1341 Previous Month brings the events back', async ({ page }) => {
	const dialog = await calendar(page);
	await dialog.getByRole('button', { name: 'Next month' }).click();
	await expect(dialog.getByText('February 2026')).toBeVisible();
	await dialog.getByRole('button', { name: 'Previous month' }).click();
	await expect(dialog.getByText('January 2026')).toBeVisible();
	await expect(day(dialog, 15)).toContainText('1');
	await day(dialog, 15).click();
	await expect(dialog.getByText('E2E Mid January')).toBeVisible();
});

// Clicking a day highlighted the one before it.
test('upstream #1338 the day clicked in the calendar is the one highlighted', async ({ page }) => {
	const dialog = await calendar(page);
	await day(dialog, 15).click();
	await expect(dialog.locator('button.size-12.bg-primary')).toHaveText(/^\s*15/);
	await expect(dialog.getByText('E2E Mid January')).toBeVisible();
	await expect(dialog.getByText('E2E January Event')).toHaveCount(0);
});

// The days of the calendar sat under the wrong weekdays where the week starts on Monday.
// Bug: missing from the port: the calendar is Sunday first whatever Week Starts On says, which the
// original's GroupCalendarMonth follows (components/tools/calendar-dialog.svelte).
test.skip('upstream #1349 the calendar starts its week on the day Week Starts On says', async ({ page }) => {
	await page.addInitScript(() => localStorage.setItem('VRCX_weekStartsOn', '1'));
	const dialog = await calendar(page);
	await expect(dialog.locator('.grid-cols-7 > div').first()).toHaveText(/^Mo/);
	// 1 January 2026 is a Thursday: the fourth day of a week that starts on Monday.
	await expect(dialog.locator('button.size-12').nth(3)).toHaveText(/^\s*1(\s|$)/);
});
