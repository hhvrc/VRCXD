import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { appearance } from '../settings/appearance.svelte.js';
import { formatDate, formatDateFilter, localDayKey, padZero } from '../helpers/format.js';
import { clock, clockFromMidnight } from '../activity/charts.js';

// The original's dateCoordinator tests. The original read the culture from the desktop host; the
// port reads the browser's language.

beforeEach(() => {
	appearance.dtIsoFormat.value = false;
	appearance.dtHour12.value = false;
	vi.stubGlobal('navigator', { language: 'en-gb' });
});

afterEach(() => {
	vi.unstubAllGlobals();
	vi.restoreAllMocks();
});

describe('formatDateFilter', () => {
	test('upstream #52 short feed times distinguish the same hour on different days', () => {
		const short = (day: number) => formatDateFilter(new Date(2025, 0, day, 13, 45).getTime(), 'short');
		expect(short(2)).toBe('02/01 13:45');
		expect(short(3)).toBe('03/01 13:45');
	});

	test('a dash for empty and invalid dates', () => {
		expect(formatDateFilter('', 'long')).toBe('-');
		expect(formatDateFilter(null, 'long')).toBe('-');
		expect(formatDateFilter(undefined, 'long')).toBe('-');
		expect(formatDateFilter('invalid-date', 'long')).toBe('-');
	});

	test('the ISO setting gives year-month-day and a 24 hour time for long', () => {
		appearance.dtIsoFormat.value = true;
		vi.stubGlobal('navigator', { language: 'ja-jp' });
		expect(formatDateFilter('2024-01-02T03:04:05Z', 'long')).toMatch(/^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$/);
	});

	// The short date in the tables stayed day/month although ISO was forced.
	test('upstream #1126 the ISO setting puts the month before the day in short dates, whatever the language', () => {
		appearance.dtIsoFormat.value = true;
		const at = new Date(2025, 1, 5, 9, 7).getTime();
		for (const language of ['en-gb', 'en-us', 'ja-jp']) {
			vi.stubGlobal('navigator', { language });
			expect(formatDateFilter(at, 'short')).toBe('02-05 09:07');
			expect(formatDateFilter(at, 'date')).toBe('2025-02-05');
		}
		appearance.dtIsoFormat.value = false;
		vi.stubGlobal('navigator', { language: 'en-us' });
		expect(formatDateFilter(at, 'short')).toBe('02/05 09:07');
	});

	test('a culture without an underscore at index 4 is used as is', () => {
		vi.stubGlobal('navigator', { language: 'en_us' });
		const spy = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('01/02/2024');
		formatDateFilter('2024-01-02T03:04:05Z', 'date');
		expect(spy).toHaveBeenCalledWith('en_us', expect.objectContaining({ year: 'numeric' }));
	});

	test('a culture with an underscore at index 4 is cut there', () => {
		vi.stubGlobal('navigator', { language: 'abcd_ef' });
		const spy = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('01/02/2024');
		formatDateFilter('2024-01-02T03:04:05Z', 'date');
		expect(spy).toHaveBeenCalledWith('abcd', expect.objectContaining({ year: 'numeric' }));
	});

	test('en-gb when there is no culture', () => {
		vi.stubGlobal('navigator', { language: '' });
		const spy = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('02/01/2024');
		formatDateFilter('2024-01-02T03:04:05Z', 'date');
		expect(spy).toHaveBeenCalledWith('en-gb', expect.objectContaining({ year: 'numeric' }));
	});

	test('the 12 hour setting uses h12 and short writes am and pm in lower case', () => {
		appearance.dtHour12.value = true;
		vi.stubGlobal('navigator', { language: 'en-us' });
		const spy = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('01/02, 10:30 PM');
		const result = formatDateFilter('2024-01-02T22:30:00Z', 'short');
		expect(spy).toHaveBeenCalledWith('en-us', expect.objectContaining({ hourCycle: 'h12' }));
		expect(result).toContain('pm');
		expect(result).not.toContain('PM');
	});
});

describe('formatDate', () => {
	test("is formatDateFilter's long date, so it follows the ISO setting", () => {
		appearance.dtIsoFormat.value = true;
		expect(formatDate('2024-01-02T03:04:05Z')).toBe(formatDateFilter('2024-01-02T03:04:05Z', 'long'));
		expect(formatDate('2024-01-02T03:04:05Z')).toMatch(/^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$/);
	});

	test('follows the 12-hour setting', () => {
		appearance.dtHour12.value = true;
		vi.stubGlobal('navigator', { language: 'en-us' });
		const spy = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('01/02/2024, 3:04:05 AM');
		formatDate('2024-01-02T03:04:05Z');
		expect(spy).toHaveBeenCalledWith('en-us', expect.objectContaining({ hourCycle: 'h12', year: 'numeric', second: 'numeric' }));
	});

	test('is empty without a date, so a title shows nothing', () => {
		expect(formatDate(undefined)).toBe('');
		expect(formatDate(null)).toBe('');
		expect(formatDate('')).toBe('');
	});
});

describe('the shared date pieces', () => {
	test('padZero writes two digits', () => {
		expect(padZero(5)).toBe('05');
		expect(padZero(12)).toBe('12');
	});

	test('localDayKey is the local day as YYYY-MM-DD', () => {
		expect(localDayKey(new Date(2026, 0, 5, 23, 59))).toBe('2026-01-05');
	});

	test('the chart clocks follow the 12-hour setting', () => {
		const date = new Date(2026, 0, 5, 13, 4, 9);
		expect(clock(date)).toBe('13:04');
		expect(clock(date, true)).toBe('13:04:09');
		expect(clockFromMidnight(30 * 60000)).toBe('00:30');

		appearance.dtHour12.value = true;
		expect(clock(date)).toBe('01:04 PM');
		expect(clock(date, true)).toBe('01:04:09 PM');
		expect(clockFromMidnight(30 * 60000)).toBe('12:30 AM');
	});
});
