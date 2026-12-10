import { expect, test } from './fixtures';

// The Activity chart page draws its hour-of-week heatmap (activity/charts.ts heatmapOption, the
// same builder as the user dialog's Activity tab) when friends were online.
test.beforeEach(async ({ page }) => {
	// The first-visit welcome would lie over the page.
	await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
});

test('the best-time heatmap is drawn when friends were online', async ({ page }) => {
	const errors: string[] = [];
	page.on('pageerror', (err) => errors.push(err.message));
	await page.route(/\/social\/best-time/, async (route) => {
		const response = await route.fetch();
		const body = await response.json();
		for (const row of body.rows) if (row.hour === 20) Object.assign(row, { averageFriends: 2.5, mostFriends: 4, occurrences: 4 });
		await route.fulfill({ response, json: body });
	});
	await page.goto('/charts-activity');
	const chart = page.locator('main [_echarts_instance_]');
	await expect(chart).toHaveCount(1);
	await expect(chart.locator('canvas').first()).toBeVisible();
	expect(errors).toEqual([]);
});
