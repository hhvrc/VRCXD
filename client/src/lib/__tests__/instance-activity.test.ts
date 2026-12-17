import { expect, test } from 'vitest';
import { detailsByVisit, onlineTime, playerBars } from '../activity/instance-activity.js';

function stay(id: number, userId: string, start: number, end: number) {
	return {
		id, userId, joinTime: new Date(start), leaveTime: new Date(end), time: end - start,
		displayName: 'Player', location: 'wrld_a:1', worldName: 'Club', isFriend: null, isFavorite: null
	};
}

// Players may be in different instances of the same world at the same time.
test('upstream #53 #1141 each instance timeline shows only the players met there', () => {
	const first = stay(1, 'me', 10, 20);
	const second = { ...stay(2, 'me', 25, 45), location: 'wrld_a:2' };
	const a = stay(3, 'a', 12, 40);
	const b = { ...stay(4, 'b', 15, 44), location: second.location };
	const visits = detailsByVisit([first, second], [[b, second], [first, a]], 'me');
	expect(onlineTime([first, second])).toBe(30);
	expect(playerBars(visits[0], 10).grouped.get('a')).toMatchObject([{ offset: 2, time: 8 }]);
	expect(playerBars(visits[1], 25).grouped.get('b')).toMatchObject([{ offset: 0, time: 19 }]);
	expect(visits.map((visit) => visit.map((entry) => entry.userId))).toEqual([['me', 'a'], ['me', 'b']]);
});

test('upstream #1189 a stale leave or a duplicate stay cannot inflate time online', () => {
	const own = [stay(1, 'me', 0, 90), stay(2, 'me', 20, 40), stay(3, 'me', 70, 110), stay(4, 'me', 120, 150)];
	expect(onlineTime(own)).toBe(140);
	expect(onlineTime([])).toBe(0);
});

test('upstream #1144 a player who stays through a return visit does not join the two charts together', () => {
	const first = stay(1, 'me', 10, 20);
	const second = stay(2, 'me', 40, 60);
	const guest = stay(3, 'guest', 0, 50);
	const gap = stay(4, 'other', 20, 40);
	const groups = detailsByVisit([first, second], [[guest, first, gap, second]], 'me');
	expect(groups).toEqual([[first, stay(3, 'guest', 10, 20)], [second, stay(3, 'guest', 40, 50)]]);
	expect(guest.time).toBe(50);
});

test('upstream #1147 rejoining players share one row with a gap for time away even when names match', () => {
	const entries = [stay(1, 'a', 10, 20), stay(2, 'b', 15, 25), stay(3, 'a', 30, 50), stay(4, 'a', 60, 80)];
	const { grouped, unique } = playerBars(entries, 5);
	expect(unique.map((e) => e.userId)).toEqual(['a', 'b']);
	expect(grouped.get('a')?.map((bar) => [bar.offset, bar.time])).toEqual([[5, 10], [10, 20], [10, 20]]);
	expect(grouped.get('b')?.[0]).toMatchObject({ offset: 10, time: 10 });
});
