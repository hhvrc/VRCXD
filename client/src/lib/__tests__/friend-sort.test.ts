import { describe, expect, test } from 'vitest';
import type { Friend } from '../api/types.js';
import { appearance } from '../settings/appearance.svelte.js';
import { friendComparator } from '../people/friend-sort.js';

// The original's getFriendsSortFunction and its compareBy* sorts, over the server's friend rows.
const friend = (fields: Partial<Friend>): Friend => ({ friendNumber: 0, friendsSince: '', userId: 'usr_x', displayName: '', trustLevel: '', state: 'online', status: 'active', ...fields }) as Friend;

describe('friend sort', () => {
	test('alphabetical sorts by display name', () => {
		const compare = friendComparator(['Sort Alphabetically']);
		const alice = friend({ displayName: 'Alice' });
		const bob = friend({ displayName: 'Bob' });
		expect(compare(alice, bob)).toBeLessThan(0);
		expect(compare(bob, alice)).toBeGreaterThan(0);
	});

	// Private friends should move out of the way until their location becomes visible.
	test('upstream #33 #238 #330 location sorting moves a formerly private friend back beside the same instance', () => {
		const compare = friendComparator(['Sort Private to Bottom', 'Sort by Location']);
		const moving = friend({ displayName: 'Ada', location: 'private' });
		const friends = [
			moving,
			friend({ displayName: 'Bob', location: 'wrld_a:2' }),
			friend({ displayName: 'Zed', location: 'wrld_a:1' })
		];
		const order = () => friends.sort(compare).map((f) => f.displayName);
		expect(order()).toEqual(['Zed', 'Bob', 'Ada']);
		moving.location = 'wrld_a:1';
		expect(order()).toEqual(['Ada', 'Zed', 'Bob']);
	});

	test('upstream #1610 private to bottom puts private locations last', () => {
		const compare = friendComparator(['Sort Private to Bottom']);
		const open = friend({ location: 'wrld_1:1', displayName: 'Same' });
		const hidden = friend({ location: 'private', displayName: 'Same' });
		expect(compare(hidden, open)).toBe(1);
		expect(compare(open, hidden)).toBe(-1);
	});

	// Friends in age-gated instances an unverified account cannot join stayed at the top of the list.
	test('upstream #1770 private to bottom puts Restricted instances under the private ones while they are hidden', () => {
		const gated = 'wrld_1:2~group(grp_a)~groupAccessType(plus)~ageGate';
		const friends = [friend({ location: gated, displayName: 'Ada' }), friend({ location: 'private', displayName: 'Bob' }), friend({ location: 'wrld_1:1', displayName: 'Cat' })];
		const order = (...methods: string[]) => [...friends].sort(friendComparator(methods)).map((f) => f.displayName);
		try {
			appearance.isAgeGatedInstancesVisible.value = false;
			expect(order('Sort Private to Bottom')).toEqual(['Cat', 'Bob', 'Ada']);
			expect(order('Sort Alphabetically')).toEqual(['Ada', 'Bob', 'Cat']);
			appearance.isAgeGatedInstancesVisible.value = true;
			expect(order('Sort Private to Bottom')).toEqual(['Ada', 'Cat', 'Bob']);
		} finally {
			appearance.isAgeGatedInstancesVisible.value = true;
		}
	});

	test('by status sorts join me before busy', () => {
		const compare = friendComparator(['Sort by Status']);
		expect(compare(friend({ status: 'join me' }), friend({ status: 'busy' }))).toBeLessThan(0);
	});

	test('by last active puts the most recently active first', () => {
		const compare = friendComparator(['Sort by Last Active']);
		const older = friend({ state: 'offline', lastActivity: '2023-01-01' });
		const newer = friend({ state: 'offline', lastActivity: '2023-06-01' });
		expect(compare(older, newer)).toBe(1);
	});

	test('by last seen puts the most recently seen first', () => {
		const compare = friendComparator(['Sort by Last Seen']);
		expect(compare(friend({ lastActivity: '2023-01-01' }), friend({ lastActivity: '2023-06-01' }))).toBe(1);
	});

	test('by time in instance puts friends pending offline at the bottom', () => {
		const compare = friendComparator(['Sort by Time in Instance']);
		const pending = friend({ pendingOffline: true, locationSince: '2023-06-01T00:00:00Z' });
		const here = friend({ pendingOffline: false, locationSince: '2023-01-01T00:00:00Z' });
		expect(compare(pending, here)).toBe(1);
		expect(compare(here, pending)).toBe(-1);
	});

	test('by time in instance puts the newest arrival first', () => {
		const compare = friendComparator(['Sort by Time in Instance']);
		const early = friend({ locationSince: '2023-01-01T00:00:00Z' });
		const late = friend({ locationSince: '2023-06-01T00:00:00Z' });
		expect(compare(late, early)).toBeLessThan(0);
	});

	test('by location sorts online friends by their location', () => {
		const compare = friendComparator(['Sort by Location']);
		expect(compare(friend({ location: 'aaa' }), friend({ location: 'zzz' }))).toBeLessThan(0);
	});

	test('a tie falls through to the next sort, and names break the last tie', () => {
		const compare = friendComparator(['Sort by Status', 'Sort Alphabetically']);
		expect(compare(friend({ displayName: 'Alice' }), friend({ displayName: 'Bob' }))).toBeLessThan(0);
		expect(friendComparator(['None'])(friend({ displayName: 'Alice' }), friend({ displayName: 'Bob' }))).toBeLessThan(0);
	});

	// Upstream's rewrite of the sort helpers onto lookup tables kept these behaviours.
	test('upstream #254 #1949 statuses go join me, online, ask me, busy, and unknown names or statuses decide nothing', () => {
		const byStatus = friendComparator(['Sort by Status']);
		const statuses = ['busy', 'ask me', 'join me', 'active'];
		const sorted = statuses.map((status) => friend({ status, displayName: 'Same' })).sort(byStatus);
		expect(sorted.map((f) => f.status)).toEqual(['join me', 'active', 'ask me', 'busy']);
		expect(byStatus(friend({ status: 'mystery' }), friend({ status: 'busy' }))).toBe(0);

		const skipped = friendComparator(['Sort by Nothing Known', 'Sort by Status']);
		expect(skipped(friend({ status: 'join me' }), friend({ status: 'busy' }))).toBeLessThan(0);
		expect(skipped(friend({ displayName: 'Same' }), friend({ displayName: 'Same' }))).toBe(0);
	});

	test('the first sort decides when it is not a tie', () => {
		const compare = friendComparator(['Sort by Status', 'Sort Alphabetically']);
		expect(compare(friend({ displayName: 'Zack', status: 'join me' }), friend({ displayName: 'Alice', status: 'busy' }))).toBeLessThan(0);
	});
});

describe('upstream #882 #937 sidebar sort', () => {
	// Users saw names starting with an accented letter sorted after Z.
	test('upstream #882 alphabetical order compares as the website does, accents beside their letters', () => {
		const compare = friendComparator(['Sort Alphabetically']);
		const names = ['Zed', 'Émile', 'Adam'].map((displayName) => friend({ displayName }));
		expect(names.sort(compare).map((f) => f.displayName)).toEqual(['Adam', 'Émile', 'Zed']);
	});

	// Users asked for a Last Seen order for the side panel.
	test('upstream #937 Sort by Last Seen orders friends by their last activity, newest first', () => {
		const compare = friendComparator(['Sort by Last Seen']);
		const friends = [friend({ displayName: 'Old', lastActivity: '2023-01-01' }), friend({ displayName: 'New', lastActivity: '2023-06-01' })];
		expect(friends.sort(compare).map((f) => f.displayName)).toEqual(['New', 'Old']);
	});
});

describe('upstream #617 #618 sidebar sort combinations', () => {
	// Users saw Sort by Status do nothing for friends in open instances once Sort Private to Bottom was on.
	test('upstream #617 private to bottom and by status together still sort the open instances by status', () => {
		const compare = friendComparator(['Sort Private to Bottom', 'Sort by Status']);
		const friends = [
			friend({ displayName: 'Hidden', location: 'private', status: 'join me' }),
			friend({ displayName: 'Busy', location: 'wrld_1:1', status: 'busy' }),
			friend({ displayName: 'Ask', location: 'wrld_1:2', status: 'ask me' }),
			friend({ displayName: 'Join', location: 'wrld_1:3', status: 'join me' })
		];
		expect(friends.sort(compare).map((f) => f.displayName)).toEqual(['Join', 'Ask', 'Busy', 'Hidden']);
	});

	// Users asked to have friends in the same instance together in the side panel.
	test('upstream #618 Sort by Location puts friends of one instance together, then by name', () => {
		const compare = friendComparator(['Sort by Location']);
		const friends = [
			friend({ displayName: 'Zed', location: 'wrld_1:1' }),
			friend({ displayName: 'Mia', location: 'wrld_1:2' }),
			friend({ displayName: 'Amy', location: 'wrld_1:1' }),
			friend({ displayName: 'Bob', location: 'wrld_1:2' })
		];
		expect(friends.sort(compare).map((f) => f.displayName)).toEqual(['Amy', 'Zed', 'Bob', 'Mia']);
	});
});
