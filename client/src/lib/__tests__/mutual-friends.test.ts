import { describe, expect, test } from 'vitest';
import { showsMutualFriends } from '#lib/people/mutual-friends.js';

describe('upstream #1481 showsMutualFriends', () => {
	test('for someone else, unless your account switched shared connections off', () => {
		expect(showsMutualFriends('usr_a', 'usr_me', { hasSharedConnectionsOptOut: false })).toBe(true);
		expect(showsMutualFriends('usr_a', 'usr_me', undefined)).toBe(true);
		expect(showsMutualFriends('usr_a', 'usr_me', { hasSharedConnectionsOptOut: true })).toBe(false);
		expect(showsMutualFriends('usr_me', 'usr_me', {})).toBe(false);
	});
});
