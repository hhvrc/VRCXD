import { describe, expect, test } from 'vitest';
import type { GameLogRow } from '../activity/game-log-sessions.js';
import { dropSessionRows, mergeNewestSessions, removedKeys } from '../activity/sessions-merge.js';

const T0 = Date.parse('2026-11-01T12:00:00Z');
const at = (seconds: number) => new Date(T0 + seconds * 1000).toISOString();
const row = (type: string, id: number, seconds: number, location: string): GameLogRow => ({ key: `${type}:${id}`, id, type, createdAt: at(seconds), location, isFriend: false, isFavorite: false });
const stay = (id: number, seconds: number, location: string) => row('Location', id, seconds, location);
const ids = (rows: GameLogRow[]) => rows.map((r) => r.key);

describe('mergeNewestSessions', () => {
	test('a stay deleted while the view is open leaves it, with the rows of its place', () => {
		const loaded = { locations: [stay(3, 300, 'C'), stay(2, 200, 'B'), stay(1, 100, 'A')], events: [row('OnPlayerJoined', 10, 310, 'C'), row('OnPlayerJoined', 11, 210, 'B'), row('OnPlayerJoined', 12, 110, 'A')] };
		// Stay 2 and its row were deleted; the page of two holds the newest stays, stay 1 is past it.
		const page = { locations: [stay(3, 300, 'C'), stay(1, 100, 'A')], events: [row('OnPlayerJoined', 10, 310, 'C'), row('OnPlayerJoined', 12, 110, 'A')], hasMore: false };
		const merged = mergeNewestSessions(loaded, page);
		expect(ids(merged.locations)).toEqual(['Location:3', 'Location:1']);
		expect(ids(merged.events)).toEqual(['OnPlayerJoined:10', 'OnPlayerJoined:12']);
	});

	test('stays older than the newest page stay loaded', () => {
		const loaded = { locations: [stay(3, 300, 'C'), stay(2, 200, 'B'), stay(1, 100, 'A')], events: [row('OnPlayerJoined', 11, 210, 'B'), row('OnPlayerJoined', 12, 110, 'A')] };
		const page = { locations: [stay(4, 400, 'D'), stay(3, 300, 'C')], events: [], hasMore: true };
		const merged = mergeNewestSessions(loaded, page);
		expect(ids(merged.locations)).toEqual(['Location:4', 'Location:3', 'Location:2', 'Location:1']);
		expect(ids(merged.events)).toEqual(['OnPlayerJoined:11', 'OnPlayerJoined:12']);
	});

	test('a single deleted row leaves while the stay stays', () => {
		const loaded = { locations: [stay(1, 100, 'A')], events: [row('OnPlayerJoined', 5, 110, 'A'), row('OnPlayerJoined', 6, 120, 'A')] };
		const page = { locations: [stay(1, 100, 'A')], events: [row('OnPlayerJoined', 6, 120, 'A')], hasMore: false };
		expect(ids(mergeNewestSessions(loaded, page).events)).toEqual(['OnPlayerJoined:6']);
	});

	test('a new stay is added in front', () => {
		const merged = mergeNewestSessions({ locations: [stay(1, 100, 'A')], events: [] }, { locations: [stay(2, 200, 'B'), stay(1, 100, 'A')], events: [], hasMore: false });
		expect(ids(merged.locations)).toEqual(['Location:2', 'Location:1']);
	});
});

describe('removed rows', () => {
	test('a key that left the topic rows is removed, one pushed off the end is not', () => {
		const before = [stay(3, 300, 'C'), row('OnPlayerJoined', 2, 200, 'B'), stay(1, 100, 'A')];
		expect(removedKeys(before, [stay(3, 300, 'C'), stay(1, 100, 'A')])).toEqual(['OnPlayerJoined:2']);
		expect(removedKeys(before, [stay(4, 400, 'D'), stay(3, 300, 'C'), row('OnPlayerJoined', 2, 200, 'B')])).toEqual([]);
		expect(removedKeys(before, [])).toEqual([]);
	});

	test('dropping a stay takes the rows of its place with it', () => {
		const loaded = { locations: [stay(2, 200, 'B'), stay(1, 100, 'A')], events: [row('OnPlayerJoined', 5, 210, 'B'), row('OnPlayerJoined', 6, 110, 'A')] };
		const left = dropSessionRows(loaded, ['Location:2']);
		expect(ids(left.locations)).toEqual(['Location:1']);
		expect(ids(left.events)).toEqual(['OnPlayerJoined:6']);
	});
});
