import { expect, test } from 'vitest';
import { activityDays, activityRows, playtimeLabels } from '../activity/user-activity-labels.js';
import { m } from '../paraglide/messages.js';
import { appearance } from '../settings/appearance.svelte.js';

test('weekday labels and minutes follow the same bucket across locale and first weekday changes', () => {
	const before = appearance.appLanguage.value;
	try {
		const rawBuckets = Array.from({ length: 168 }, (_, i) => i + 1);
		const view = { rawBuckets, normalizedBuckets: rawBuckets.map((n) => n / 168) };
		appearance.appLanguage.value = 'en';
		const sunday = activityRows(view, activityDays(), 0, m.dialog_user_activity_minutes_online());
		expect(sunday.tooltip(2, 0)).toBe('Sun 02:00<br/><b>3</b> min online');

		appearance.appLanguage.value = 'ja';
		const monday = activityRows(view, activityDays(), 1, m.dialog_user_activity_overlap_minutes_overlap());
		expect(monday.dayLabels[0]).toBe('月曜日');
		expect(monday.data[2]).toEqual([2, 0, 27 / 168]);
		expect(monday.tooltip(2, 0)).toBe('月曜日 02:00<br/><b>27</b> 分の重なり');
		expect(monday.data[146]).toEqual([2, 6, 3 / 168]);
		expect(monday.tooltip(2, 6)).toBe('日曜日 02:00<br/><b>3</b> 分の重なり');
	} finally {
		appearance.appLanguage.value = before;
	}
});

test('playtime labels use the selected locale for daily averages, points and visit totals', () => {
	const before = appearance.appLanguage.value;
	try {
		appearance.appLanguage.value = 'en';
		const en = playtimeLabels();
		expect(en.average(5400000)).toBe('1.5h');
		expect(en.total(90060000)).toBe('1d 1h 1m');
		expect(en.point(1.999)).toBe('2h 0m');
		appearance.appLanguage.value = 'ja';
		const ja = playtimeLabels();
		expect(ja.average(120000)).toMatch(/^2\s*分$/);
		expect(ja.point(1.5)).toMatch(/^1\s*時間 30\s*分$/);
		expect(ja.total(0)).toMatch(/^0\s*分$/);
	} finally {
		appearance.appLanguage.value = before;
	}
});
