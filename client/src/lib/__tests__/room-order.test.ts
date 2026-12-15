import { describe, expect, test } from 'vitest';
import { sortRooms } from '#lib/instances/room-order.js';

const room = (location: string, occupants: number, friends = 0) => ({ location, occupants, friends: Array.from({ length: friends }) });

// Clicking an instance opened the world with it somewhere in the list.
describe('upstream #597 the instance the world was opened from is at the top', () => {
	const rooms = [room('wrld_a:1', 30, 3), room('wrld_a:2', 5), room('wrld_a:3', 20), room('wrld_a:4', 1, 1)];
	const order = (opened: string, current = '') => sortRooms(rooms, opened, current).map((r) => r.location);

	test('it comes first, then the one the game is in, then by friends, players and id', () => {
		expect(order('wrld_a:2', 'wrld_a:4')).toEqual(['wrld_a:2', 'wrld_a:4', 'wrld_a:1', 'wrld_a:3']);
		expect(order('wrld_a:3')).toEqual(['wrld_a:3', 'wrld_a:1', 'wrld_a:4', 'wrld_a:2']);
	});

	test('by players when neither has friends, and by id when all is equal', () => {
		expect(order('')).toEqual(['wrld_a:1', 'wrld_a:4', 'wrld_a:3', 'wrld_a:2']);
		expect(sortRooms([room('wrld_a:9', 1), room('wrld_a:8', 1)], '', '').map((r) => r.location)).toEqual(['wrld_a:8', 'wrld_a:9']);
	});
});
