import { describe, expect, test } from 'vitest';
import { sortGroupRooms } from '#lib/groups/group-rooms.js';

const rooms = [
	{ location: 'wrld_c', memberCount: 9 },
	{ location: 'wrld_b', memberCount: 2 },
	{ location: 'wrld_a', memberCount: 2 },
	{ location: 'wrld_friend', memberCount: 1 },
	{ location: 'wrld_friends', memberCount: 1 },
	{ location: 'wrld_own' }
];
const friends = ['wrld_friend', 'wrld_friends', 'wrld_friends', 'offline', null];
const order = (own: string, list = rooms) => sortGroupRooms(list, friends, own).map((r) => r.location);

describe('upstream #1419 sortGroupRooms', () => {
	test('yours first, then by friends, players and location, however they were listed', () => {
		const expected = ['wrld_own', 'wrld_friends', 'wrld_friend', 'wrld_c', 'wrld_a', 'wrld_b'];
		expect(order('wrld_own')).toEqual(expected);
		expect(order('wrld_own', [...rooms].reverse())).toEqual(expected);
	});
	test('is left as it was given when you are in none of them', () => {
		const given = [...rooms];
		expect(order('')[0]).toBe('wrld_friends');
		expect(rooms).toEqual(given);
	});
});
