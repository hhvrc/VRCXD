import { beforeEach, describe, expect, test, vi } from 'vitest';
import {
	averageText,
	barPercent,
	dropPercent,
	hasPlaytime,
	heatGrid,
	isActivityPeriod,
	periodQuery,
	ranked,
	utcOffsetMinutes,
	weekdayLabels,
	weekOrder,
	type HourOfWeekRow,
	type PeriodSummary
} from '../activity/social.js';

const calls = vi.hoisted(() => [] as { path: string; query: unknown }[]);
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: { get: vi.fn(async (path: string, query?: unknown) => (calls.push({ path, query }), {})) }
}));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/usr_me${rest}` }));

const socialApi = await import('../activity/social-api.js');

beforeEach(() => {
	calls.length = 0;
});

/** A date whose time zone is the given number of minutes east of UTC, as getTimezoneOffset reports it. */
const zoned = (minutesEast: number) => ({ getTimezoneOffset: () => -minutesEast }) as Date;

const cell = (weekday: number, hour: number, averageFriends: number, mostFriends = Math.ceil(averageFriends)): HourOfWeekRow => ({ weekday, hour, averageFriends, mostFriends, timesAllOnline: 0, occurrences: 4 });

describe('Activity page requests', () => {
	test('the browser offset is sent east-positive, the opposite of getTimezoneOffset', () => {
		// Berlin in summer: JavaScript says -120, the server wants 120.
		expect(utcOffsetMinutes(zoned(120))).toBe(120);
		expect(utcOffsetMinutes(zoned(-300))).toBe(-300);
		expect(utcOffsetMinutes(zoned(330))).toBe(330);
		// Never a negative zero, which would be sent as "-0".
		expect(Object.is(utcOffsetMinutes(zoned(0)), 0)).toBe(true);
		expect(periodQuery('30d', zoned(-480))).toEqual({ window: '30d', utcOffsetMinutes: -480 });
	});

	test('the summary and the best time are asked on the routes the server serves, with the period and the offset', async () => {
		await socialApi.fetchPeriodSummary('7d', zoned(60));
		await socialApi.fetchBestTime('all', zoned(-300));

		expect(calls).toEqual([
			{ path: '/1/accounts/usr_me/social/summary', query: { window: '7d', utcOffsetMinutes: 60, limit: 10 } },
			{ path: '/1/accounts/usr_me/social/best-time', query: { window: 'all', utcOffsetMinutes: -300 } }
		]);
	});

	test('only the periods the page offers are taken from the toggle', () => {
		expect(isActivityPeriod('90d')).toBe(true);
		expect(isActivityPeriod('all')).toBe(true);
		// The toggle group reports an empty value when the pressed item is pressed again.
		expect(isActivityPeriod('')).toBe(false);
		expect(isActivityPeriod('14d')).toBe(false);
	});
});

describe('Activity page rows', () => {
	test('rows keep their order and get a rank and a bar against the largest', () => {
		const rows = ranked(
			[
				{ id: 'a', timeMs: 200 },
				{ id: 'b', timeMs: 100 },
				{ id: 'c', timeMs: 1 }
			],
			(r) => r.timeMs
		);

		expect(rows.map((r) => [r.id, r.rank, r.percent])).toEqual([
			['a', 1, 100],
			['b', 2, 50],
			// Too thin to see, so the floor.
			['c', 3, 4]
		]);
		expect(ranked([], () => 1)).toEqual([]);
	});

	test('a bar is a share of the longest, floored, and never wider than the track', () => {
		expect(barPercent(50, 200)).toBe(25);
		expect(barPercent(0, 200)).toBe(4);
		expect(barPercent(5, 0)).toBe(4);
		expect(barPercent(300, 200)).toBe(100);
	});

	test('a fading friend drops by the share of the earlier time that is gone', () => {
		expect(dropPercent({ timeMs: 1_800_000, previousTimeMs: 7_200_000 })).toBe(75);
		expect(dropPercent({ timeMs: 0, previousTimeMs: 3_600_000 })).toBe(100);
		// Not fading at all, and nothing to compare with.
		expect(dropPercent({ timeMs: 9, previousTimeMs: 3 })).toBe(0);
		expect(dropPercent({ timeMs: 0, previousTimeMs: 0 })).toBe(0);
	});

	test('a period without game log is told apart from one with playtime', () => {
		const summary = (visits: number, people: number) =>
			({ own: { totals: { visits } }, mostTimeWith: { rows: Array.from({ length: people }, () => ({})) } }) as unknown as PeriodSummary;

		expect(hasPlaytime(null)).toBe(false);
		expect(hasPlaytime(summary(0, 0))).toBe(false);
		expect(hasPlaytime(summary(3, 0))).toBe(true);
		expect(hasPlaytime(summary(0, 1))).toBe(true);
	});

	test('averages show one decimal only when there is one', () => {
		expect(averageText(3)).toBe('3');
		expect(averageText(3.44)).toBe('3.4');
		expect(averageText(2.96)).toBe('3');
		expect(averageText(0)).toBe('0');
	});
});

describe('Activity page hour-of-week grid', () => {
	test('the week begins on the day the setting names', () => {
		expect(weekOrder(1)).toEqual([1, 2, 3, 4, 5, 6, 0]);
		expect(weekOrder(0)).toEqual([0, 1, 2, 3, 4, 5, 6]);
		expect(weekOrder(6)).toEqual([6, 0, 1, 2, 3, 4, 5]);
		expect(weekdayLabels(1, 'en-US')).toEqual(['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun']);
		expect(weekdayLabels(0, 'en-US')[0]).toBe('Sun');
		expect(weekdayLabels(6, 'en-US').slice(0, 2)).toEqual(['Sat', 'Sun']);
	});

	test('the server\'s ISO weekdays land on the right row for each week start', () => {
		// Monday 21:00 is the busiest hour; Sunday 10:00 half as busy.
		const rows = [cell(1, 21, 4, 6), cell(7, 10, 2)];

		const mondayFirst = heatGrid(rows, 1);
		const sundayFirst = heatGrid(rows, 0);
		const saturdayFirst = heatGrid(rows, 6);

		expect(mondayFirst.peak).toBe(4);
		expect(mondayFirst.cells).toHaveLength(168);
		expect(mondayFirst.cells.filter((c) => c[2] > 0)).toEqual([
			[21, 0, 1],
			[10, 6, 0.5]
		]);
		expect(sundayFirst.cells.filter((c) => c[2] > 0)).toEqual([
			[10, 0, 0.5],
			[21, 1, 1]
		]);
		expect(saturdayFirst.cells.filter((c) => c[2] > 0)).toEqual([
			[10, 1, 0.5],
			[21, 2, 1]
		]);
		// The tooltip reads the server's own numbers for the cell under the pointer.
		expect(sundayFirst.at(21, 1)?.mostFriends).toBe(6);
		expect(sundayFirst.at(21, 0)).toBeUndefined();
	});

	test('a grid with nobody online is all zeros and has no peak', () => {
		const empty = heatGrid([cell(3, 12, 0)], 1);

		expect(empty.peak).toBe(0);
		expect(empty.cells.every((c) => c[2] === 0)).toBe(true);
		expect(heatGrid([], 1).cells).toHaveLength(168);
	});

	test('rows the grid has no cell for are left out rather than drawn in the wrong place', () => {
		const grid = heatGrid([cell(2, 24, 9), cell(2, -1, 9), cell(2, 5, 1)], 1);

		expect(grid.peak).toBe(1);
		expect(grid.cells.filter((c) => c[2] > 0)).toEqual([[5, 1, 1]]);
	});
});
