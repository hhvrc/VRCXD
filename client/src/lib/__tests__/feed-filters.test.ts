import { describe, expect, it } from 'vitest';
import {
	MAX_FEED_EXCLUDED_USERS,
	excludeParam,
	excludePickerOptions,
	excludeUser,
	readExcludedUsers,
	setExcludedUsers,
	storedExcludedUsers
} from '../activity/feed-filters.js';

// The Feed's exclude filter, the original's feedTable.excludedUserIds, excludeFeedUser and
// saveExcludedUsers (legacy/src/stores/feed.js, upstream b948a39d). The server leaves the users out
// (FeedEndpointTests); this is the list the page keeps and sends.

const none = () => undefined;

describe('the excluded users the feed keeps', () => {
	it('reads what the original stores, an object of id to name, as a JSON string or the object', () => {
		const stored = { usr_a: 'Alice', usr_b: 'Bob' };
		expect([...readExcludedUsers(JSON.stringify(stored))]).toEqual([['usr_a', 'Alice'], ['usr_b', 'Bob']]);
		expect([...readExcludedUsers(stored)]).toEqual([['usr_a', 'Alice'], ['usr_b', 'Bob']]);
		expect(storedExcludedUsers(readExcludedUsers(stored))).toEqual(stored);
	});

	it('reads anything else as none, and keeps only user ids, named by their id when the name is missing', () => {
		expect(readExcludedUsers('{not json').size).toBe(0);
		expect(readExcludedUsers(['usr_a']).size).toBe(0);
		expect(readExcludedUsers(null).size).toBe(0);
		expect([...readExcludedUsers({ usr_a: 3, wrld_x: 'World', usr_b: '' })]).toEqual([['usr_a', 'usr_a'], ['usr_b', 'usr_b']]);
	});

	it('Hide from feed adds the user with the name the row showed, once', () => {
		const one = excludeUser(new Map(), 'usr_a', 'Alice');
		expect([...one]).toEqual([['usr_a', 'Alice']]);
		// Already there, or no user: the same list, so the page does not look the feed up again.
		expect(excludeUser(one, 'usr_a', 'Alicia')).toBe(one);
		expect(excludeUser(one, '', 'Nobody')).toBe(one);
	});

	it("the picker's selection takes each friend's current name, else the kept one, else the id", () => {
		const kept = new Map([['usr_gone', 'Old Friend']]);
		const next = setExcludedUsers(kept, ['usr_gone', 'usr_friend', 'usr_unknown', 'usr_friend'], (id) => (id === 'usr_friend' ? 'Friend' : undefined));
		expect([...next]).toEqual([['usr_gone', 'Old Friend'], ['usr_friend', 'Friend'], ['usr_unknown', 'usr_unknown']]);
		expect(excludeParam(next)).toBe('usr_gone,usr_friend,usr_unknown');
		expect(excludeParam(new Map())).toBe('');
	});

	it('stops at the number the server reads', () => {
		const ids = Array.from({ length: MAX_FEED_EXCLUDED_USERS + 5 }, (_, i) => `usr_${i}`);
		const full = setExcludedUsers(new Map(), ids, none);
		expect(full.size).toBe(MAX_FEED_EXCLUDED_USERS);
		expect(excludeUser(full, 'usr_more', 'More')).toBe(full);
		expect(readExcludedUsers(Object.fromEntries(ids.map((id) => [id, id]))).size).toBe(MAX_FEED_EXCLUDED_USERS);
	});
});

describe("the exclude picker's rows", () => {
	const friends = [
		{ userId: 'usr_off', displayName: 'Zed', state: 'offline' },
		{ userId: 'usr_on2', displayName: 'Bea', state: 'online' },
		{ userId: 'usr_on1', displayName: 'Amy', state: 'online' },
		{ userId: 'usr_act', displayName: 'Cal', state: 'active' },
		{ userId: 'usr_hidden', displayName: 'Hid', state: 'online' }
	];

	it('lists the excluded first, then the other friends online, active and offline, each section by name below a line', () => {
		const options = excludePickerOptions(new Map([['usr_hidden', 'Hid (kept)'], ['usr_gone', 'Gone']]), friends, (id) => friends.find((f) => f.userId === id)?.displayName);
		expect(options).toEqual([
			{ value: 'usr_hidden', label: 'Hid' },
			{ value: 'usr_gone', label: 'Gone' },
			{ value: 'usr_on1', label: 'Amy', separator: true },
			{ value: 'usr_on2', label: 'Bea', separator: false },
			{ value: 'usr_act', label: 'Cal', separator: true },
			{ value: 'usr_off', label: 'Zed', separator: true }
		]);
	});

	it('draws no line above the first row when nobody is excluded', () => {
		expect(excludePickerOptions(new Map(), friends.slice(0, 1), none)).toEqual([{ value: 'usr_off', label: 'Zed', separator: false }]);
	});
});
