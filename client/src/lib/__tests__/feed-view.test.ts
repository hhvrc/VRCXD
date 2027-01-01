import { describe, expect, test } from 'vitest';
import type { FeedEntry } from '../api/types.js';
import { feedRowMatches, feedRowMatchesSearch, mergeFeed, type FeedQuery } from '../activity/feed-view.js';

const iso = (second: number) => new Date(Date.UTC(2026, 11, 2, 19, 0, second)).toISOString();
const row = (key: string, second: number, more: Partial<FeedEntry> = {}): FeedEntry => ({
	key,
	type: key.split(':')[0] as FeedEntry['type'],
	rowId: Number(key.split(':')[1]),
	createdAt: iso(second),
	userId: 'usr_bob',
	displayName: 'Bob',
	isFavorite: false,
	...more
});
const all: FeedQuery = { types: [], vip: false, search: '', from: '', to: '', excluded: new Set() };
const q = (more: Partial<FeedQuery>): FeedQuery => ({ ...all, ...more });

describe('feed row matching', () => {
	test('upstream #360 types, excluded users and vip', () => {
		const gps = row('GPS:1', 1);
		expect(feedRowMatches(gps, all)).toBe(true);
		expect(feedRowMatches(gps, q({ types: ['Status', 'Bio'] }))).toBe(false);
		expect(feedRowMatches(gps, q({ types: ['GPS'] }))).toBe(true);
		expect(feedRowMatches(gps, q({ excluded: new Set(['usr_bob']) }))).toBe(false);
		expect(feedRowMatches(gps, q({ excluded: new Set(['usr_x']) }))).toBe(true);
		expect(feedRowMatches(gps, q({ vip: true }))).toBe(false);
		expect(feedRowMatches(row('GPS:1', 1, { isFavorite: true }), q({ vip: true }))).toBe(true);
	});

	test('the date range is inclusive at both ends', () => {
		const r = row('GPS:1', 10);
		expect(feedRowMatches(r, q({ from: iso(10), to: iso(10) }))).toBe(true);
		expect(feedRowMatches(r, q({ from: iso(11) }))).toBe(false);
		expect(feedRowMatches(r, q({ to: iso(9) }))).toBe(false);
	});

	test('a search reads each type as GET feed does, ignoring case', () => {
		const gps = row('GPS:1', 1, { location: 'wrld_a:1', worldName: 'Black Cat', groupName: 'Club', previousLocation: 'wrld_b:2' });
		expect(feedRowMatchesSearch(gps, ' bob ')).toBe(true);
		expect(feedRowMatchesSearch(gps, 'black c')).toBe(true);
		expect(feedRowMatchesSearch(gps, 'club')).toBe(true);
		expect(feedRowMatchesSearch(gps, 'nothing')).toBe(false);
		expect(feedRowMatchesSearch(gps, 'wrld_b')).toBe(true);
		expect(feedRowMatchesSearch(gps, 'wrld_z')).toBe(false);
		// A location search is for presence rows: the name does not count, and other types have no location.
		expect(feedRowMatchesSearch(row('Status:1', 1, { status: 'wrld_a' }), 'wrld_a')).toBe(false);

		const status = row('Status:2', 1, { status: 'busy', statusDescription: 'Working', previousStatusDescription: 'Sleeping' });
		expect([feedRowMatchesSearch(status, 'busy'), feedRowMatchesSearch(status, 'work'), feedRowMatchesSearch(status, 'sleep')]).toEqual([true, true, false]);

		const bio = row('Bio:3', 1, { bio: 'hello there', previousBio: 'old words', bioLinks: ['https://x.test/me'] });
		expect([feedRowMatchesSearch(bio, 'there'), feedRowMatchesSearch(bio, 'x.test'), feedRowMatchesSearch(bio, 'old words')]).toEqual([true, true, false]);
	});

	test('on an avatar row the words private and public choose own or other avatars', () => {
		const own = row('Avatar:1', 1, { ownerId: 'usr_bob', avatarName: 'Cat' });
		const other = row('Avatar:2', 1, { ownerId: 'usr_other', avatarName: 'Dog' });
		expect([feedRowMatchesSearch(own, 'Cat'), feedRowMatchesSearch(own, 'Dog')]).toEqual([true, false]);
		expect([feedRowMatchesSearch(own, 'private'), feedRowMatchesSearch(other, 'private')]).toEqual([true, false]);
		expect([feedRowMatchesSearch(own, 'public'), feedRowMatchesSearch(other, 'public')]).toEqual([false, true]);
		// The words do not hide a row that names them otherwise, as the server's OR.
		expect(feedRowMatchesSearch(row('Avatar:3', 1, { ownerId: 'usr_other', avatarName: 'Private Eye' }), 'private')).toBe(true);
	});

	test('an Offline row is searched by the world it carries (the one left), not the event instance', () => {
		const offline = row('Offline:4', 1, { location: 'wrld_a:1', worldName: 'Left World' });
		expect(feedRowMatchesSearch(offline, 'left world')).toBe(true);
	});
});

describe('mergeFeed', () => {
	test('with no live rows the table is what REST read', () => {
		const rest = [row('GPS:2', 9), row('GPS:1', 5)];
		expect(mergeFeed([], rest, all, 1)).toEqual([rest[0]]);
	});

	test('live rows replace REST ones, a hidden one is dropped, older REST rows stay', () => {
		const live = [row('GPS:5', 20), row('GPS:4', 15, { displayName: 'Robert' }), row('GPS:3', 10)];
		const rest = [row('GPS:4', 15), row('GPS:6', 17, { displayName: 'gone' }), row('GPS:3', 10), row('GPS:1', 5)];
		const merged = mergeFeed(live, rest, all, 10);
		expect(merged.map((r) => r.key)).toEqual(['GPS:5', 'GPS:4', 'GPS:3', 'GPS:1']);
		expect(merged[1].displayName).toBe('Robert');
	});

	test('a row at the floor itself that only REST has is kept', () => {
		const merged = mergeFeed([row('GPS:5', 10)], [row('GPS:4', 10)], all, 10);
		expect(merged.map((r) => r.key)).toEqual(['GPS:5', 'GPS:4']);
	});

	// After switching filters, the feed could stay stuck on an earlier selection.
	test('upstream #1630 filters, search, dates and vip apply to the live rows, so those views stay live', () => {
		const live = [row('GPS:9', 30, { isFavorite: true }), row('Status:8', 25, { status: 'busy' }), row('GPS:7', 20, { userId: 'usr_x', displayName: 'Xan' })];
		const rest = [row('GPS:1', 5)];
		expect(mergeFeed(live, rest, q({ types: ['Status'] }), 10).map((r) => r.key)).toEqual(['Status:8', 'GPS:1']);
		expect(mergeFeed(live, [], q({ vip: true }), 10).map((r) => r.key)).toEqual(['GPS:9']);
		expect(mergeFeed(live, [], q({ search: 'xan' }), 10).map((r) => r.key)).toEqual(['GPS:7']);
		expect(mergeFeed(live, [], all, 10).map((r) => r.key)).toEqual(['GPS:9', 'Status:8', 'GPS:7']);
		expect(mergeFeed(live, [], q({ from: iso(22), to: iso(28) }), 10).map((r) => r.key)).toEqual(['Status:8']);
		expect(mergeFeed(live, [], q({ excluded: new Set(['usr_x']) }), 10).map((r) => r.key)).toEqual(['GPS:9', 'Status:8']);
	});

	test('a row newer than the live window is not taken from REST, and the table is cut to max', () => {
		const live = [row('GPS:3', 30), row('GPS:2', 20)];
		const rest = [row('GPS:9', 99), row('GPS:1', 10)];
		expect(mergeFeed(live, rest, all, 3).map((r) => r.key)).toEqual(['GPS:3', 'GPS:2', 'GPS:1']);
		expect(mergeFeed(live, rest, all, 2).map((r) => r.key)).toEqual(['GPS:3', 'GPS:2']);
	});
});
