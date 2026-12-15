import { describe, expect, test } from 'vitest';
import { monthGrid } from '#lib/helpers/month-grid.js';

describe('upstream #1349 monthGrid', () => {
	test.each([0, 1, 6])('six weeks around the month, each beginning on day %s', (weekStartsOn) => {
		const grid = monthGrid(new Date(2026, 0, 31), weekStartsOn);
		expect(grid).toHaveLength(42);
		expect(grid[0].getDay()).toBe(weekStartsOn);
		expect(grid.filter((d) => d.getMonth() === 0)).toHaveLength(31);
		// The first of the month is within the first week.
		expect(grid.findIndex((d) => d.getMonth() === 0)).toBeLessThan(7);
	});
	test('a month that begins on the week’s first day begins the grid', () => {
		expect(monthGrid(new Date(2025, 8, 15), 1)[0]).toEqual(new Date(2025, 8, 1));
	});
});
