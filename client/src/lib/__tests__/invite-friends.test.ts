import { expect, test } from 'vitest';
import { addRecipients, inviteFriends } from '../people/invite-friends.js';

test('upstream #721 bulk invite keeps earlier picks, lists people here first and never treats private as a room', () => {
	const location = 'wrld_test:42';
	const friends = ['elsewhere', 'one', 'two', 'vip', 'away'].map((name, i) => ({
		userId: name, displayName: name, state: i === 4 ? 'active' : 'online', location: i === 1 || i === 2 ? location : 'private'
	}));
	const favorites = new Set(['one', 'vip']);
	const { inInstance, vip, others, active } = inviteFriends(friends, location, favorites);
	expect([...inInstance, ...vip, ...others, ...active].map((f) => f.userId)).toEqual(['one', 'two', 'vip', 'elsewhere', 'away']);
	expect(addRecipients(['vip', 'two'], inInstance.map((f) => f.userId))).toEqual(['vip', 'two', 'one']);
	expect(inviteFriends(friends, 'private', favorites).inInstance).toEqual([]);
});
