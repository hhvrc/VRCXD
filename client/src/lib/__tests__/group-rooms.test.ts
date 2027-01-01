import { describe, expect, test } from 'vitest';
import { groupRoomRosters, groupRoomsFor, sortGroupRooms } from '#lib/groups/group-rooms.js';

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

// The group popup had no list of the group's instances.
describe('upstream #569 the instances tab of a group', () => {
	const group = 'grp_1';
	const mine = `wrld_x:1~group(${group})`;
	const friendsRoom = `wrld_y:2~group(${group})`;

	test('adds the group instances a friend or you are in that VRChat did not list, and no other group\'s', () => {
		const listed = [{ location: `wrld_z:3~group(${group})`, memberCount: 5 }];
		const shown = groupRoomsFor(group, listed, [friendsRoom, 'wrld_q:1~group(grp_2)', 'private'], mine).map((r) => r.location);
		expect(shown).toEqual([mine, friendsRoom, listed[0].location]);
	});

	test('the active game roster replaces stale locations and keeps travelers and other rooms', () => {
		const listed: { location: string }[] = [];
		const users = [
			{ userId: 'usr_here', location: 'private' },
			{ userId: 'usr_left', location: mine },
			{ userId: 'usr_next', location: 'traveling', travelingToLocation: mine },
			{ userId: 'usr_elsewhere', location: friendsRoom }
		];
		const game = { location: mine, playerIds: new Set(['usr_here', 'usr_stranger']), friendIds: new Set(['usr_here']) };
		const [here, there] = groupRoomRosters(group, listed, users, mine, game);
		expect(here.room.location).toBe(mine);
		expect(here.friends).toEqual([users[0], users[2]]);
		expect(here.friendIds).toEqual(new Set(['usr_here', 'usr_next']));
		expect(there.friendIds).toEqual(new Set(['usr_elsewhere']));
		expect(groupRoomRosters(group, listed, users, mine, { ...game, friendIds: undefined })[0].friends).toEqual([users[1], users[2]]);
		expect(groupRoomRosters(group, listed, users, '', game).find((r) => r.room.location === mine)?.friends).toEqual([users[1], users[2]]);
		expect(groupRoomRosters('grp_2', listed, users, mine, game)).toEqual([]);
	});

	test('an instance VRChat listed is not added twice', () => {
		const listed = [{ location: friendsRoom, memberCount: 1 }];
		expect(groupRoomsFor(group, listed, [friendsRoom, friendsRoom], '')).toHaveLength(1);
	});
});
