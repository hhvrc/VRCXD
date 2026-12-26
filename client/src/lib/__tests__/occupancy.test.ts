import { expect, test } from 'vitest';
import { countAt, occupancy, occupancyOption } from '../activity/occupancy.js';

function stay(userId: string, start: number, end: number) {
	return {
		id: start, userId, joinTime: new Date(start), leaveTime: new Date(end), time: end - start,
		displayName: userId, location: 'wrld_a:1', worldName: 'Club', isFriend: null, isFavorite: null
	};
}

// An event's host had to count the bars to know how many came, and could not see when most were there.
test('upstream #1936 the number of players at each moment, with the peak and when it was first reached', () => {
	const { points, peak } = occupancy([stay('me', 100, 200), stay('a', 110, 150), stay('b', 120, 130), stay('c', 140, 200)], 100, 200);
	expect(points).toEqual([[100, 1], [110, 2], [120, 3], [130, 2], [140, 3], [150, 2], [200, 2]]);
	expect(peak).toEqual({ count: 3, at: 120 });
	expect([99, 100, 119, 120, 129, 200].map((at) => countAt(points, at))).toEqual([0, 1, 2, 3, 3, 2]);
});

test('overlapping stays of one player count once, and a leave and a join at one moment are not both there', () => {
	const { points, peak } = occupancy([stay('a', 0, 50), stay('a', 20, 40), stay('a', 45, 70), stay('b', 70, 90)], 0, 100);
	expect(points).toEqual([[0, 1], [90, 0], [100, 0]]);
	expect(peak).toEqual({ count: 1, at: 0 });
});

test('stays outside the window do not count, and nobody there is zero', () => {
	expect(occupancy([stay('a', 0, 10), stay('b', 5, 60)], 20, 50).points).toEqual([[20, 1], [50, 1]]);
	expect(occupancy([stay('a', 30, 40)], 20, 50).points).toEqual([[20, 0], [30, 1], [40, 0], [50, 0]]);
	expect(occupancy([], 20, 50)).toEqual({ points: [[20, 0], [50, 0]], peak: { count: 0, at: 20 } });
});

test('the tooltip reads the count at the pointer, between two changes too', () => {
	const option = occupancyOption(occupancy([stay('me', 100, 200), stay('a', 150, 200)], 100, 200), (count) => `${count} players`);
	const format = (option.tooltip as { formatter: (params: unknown) => string }).formatter;
	expect(format([{ axisValue: 49 }])).toContain('1 players');
	expect(format([{ axisValue: 50 }])).toContain('2 players');
});
