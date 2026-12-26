import { describe, expect, test } from 'vitest';
import type { Friend } from '../api/types.js';
import { stayDuration, worldGroups } from '../people/friend-worlds.js';

const friend = (userId: string, location: string, extra: Partial<Friend> = {}) => ({ userId, displayName: userId, state: 'online', location, ...extra }) as Friend;
const located = (f: Friend) => f.location ?? '';
const shape = (friends: Friend[], locationOf = located) =>
	worldGroups(friends, locationOf).map((world) => [world.worldId, world.count, world.instances.map((instance) => [instance.instanceId, instance.members.map((f) => f.userId)])]);

// The grid lacked the sidebar's indication of time spent in the instance.
test('upstream #1505 only a visible current stay gets a duration', () => {
	const now = Date.parse('2026-01-01T12:30:00Z');
	const here = friend('a', 'wrld_a:1', { locationSince: '2026-01-01T12:00:00Z' });
	expect(stayDuration(here, now, true)).toBe(1800000);
	expect(stayDuration(here, now + 60000, true)).toBe(1860000);
	for (const location of ['private', 'traveling', 'wrld_a:1~ageGate'])
		expect(stayDuration({ ...here, location }, now, false)).toBeNull();
	expect(stayDuration({ ...here, state: 'offline' }, now, true)).toBeNull();
	expect(stayDuration({ ...here, locationSince: 'missing' }, now, true)).toBeNull();
});

describe('Friends Locations worlds view', () => {
	test('upstream #579 friends are grouped by world, then by instance, the fullest first', () => {
		const friends = [
			friend('a', 'wrld_small:1'),
			friend('b', 'wrld_big:7~friends(usr_x)'),
			friend('c', 'wrld_big:2'),
			friend('d', 'wrld_big:2'),
			friend('e', 'wrld_big:2'),
			friend('f', 'wrld_big:7~friends(usr_x)')
		];
		expect(shape(friends)).toEqual([
			[
				'wrld_big',
				5,
				[
					['wrld_big:2', ['c', 'd', 'e']],
					['wrld_big:7~friends(usr_x)', ['b', 'f']]
				]
			],
			['wrld_small', 1, [['wrld_small:1', ['a']]]]
		]);
	});

	test('upstream #609 friends in an accessible group instance are listed together', () => {
		const location = 'wrld_club:1~group(grp_club)~groupAccessType(plus)~region(eu)';
		expect(shape([friend('a', location), friend('b', location), friend('c', 'private')])).toEqual([
			['wrld_club', 2, [[location, ['a', 'b']]]]
		]);
	});

	test('a world with many small instances outranks a world with one bigger instance', () => {
		const friends = [friend('a', 'wrld_one:1'), friend('b', 'wrld_one:1'), friend('c', 'wrld_many:1'), friend('d', 'wrld_many:2'), friend('e', 'wrld_many:3')];
		expect(worldGroups(friends, located).map((world) => world.worldId)).toEqual(['wrld_many', 'wrld_one']);
	});

	test('private, traveling and offline friends are left out, and so is anyone not online', () => {
		const friends = [
			friend('a', 'private'),
			friend('b', 'traveling', { travelingToLocation: 'wrld_1:1' }),
			friend('c', 'offline'),
			friend('d', ''),
			friend('e', 'wrld_1:1', { state: 'active' }),
			friend('f', 'wrld_1:1', { state: 'offline' }),
			friend('g', 'wrld_1'),
			friend('h', 'wrld_1:1')
		];
		expect(shape(friends)).toEqual([['wrld_1', 1, [['wrld_1:1', ['h']]]]]);
	});

	test('equal counts order by id, whatever order the friends come in', () => {
		const friends = [friend('a', 'wrld_b:2'), friend('b', 'wrld_a:9'), friend('c', 'wrld_b:1'), friend('d', 'wrld_a:3')];
		const expected = [
			['wrld_a', 2, [['wrld_a:3', ['d']], ['wrld_a:9', ['b']]]],
			['wrld_b', 2, [['wrld_b:1', ['c']], ['wrld_b:2', ['a']]]]
		];
		expect(shape(friends)).toEqual(expected);
		expect(shape([...friends].reverse())).toEqual(expected);
	});

	test('members keep the order they were given in', () => {
		const friends = [friend('z', 'wrld_1:1'), friend('a', 'wrld_1:1'), friend('m', 'wrld_1:1')];
		expect(worldGroups(friends, located)[0].instances[0].members.map((f) => f.userId)).toEqual(['z', 'a', 'm']);
	});

	test('the location comes from the caller, so a private friend seen in the own instance is placed there', () => {
		const friends = [friend('a', 'private'), friend('b', 'wrld_1:1')];
		expect(shape(friends, (f) => (f.userId === 'a' ? 'wrld_1:1' : located(f)))).toEqual([['wrld_1', 2, [['wrld_1:1', ['a', 'b']]]]]);
	});

	test('a short name on one friend\'s tag does not split the instance', () => {
		const friends = [friend('a', 'wrld_1:1~region(eu)&shortName=abcd1234'), friend('b', 'wrld_1:1~region(eu)')];
		expect(shape(friends)).toEqual([['wrld_1', 2, [['wrld_1:1~region(eu)', ['a', 'b']]]]]);
	});
});
