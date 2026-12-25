import { describe, expect, test } from 'vitest';
import { create, type MessageInitShape } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import { FeedRowSchema } from '../gen/vrcx_live_pb.js';
import type { FeedEntry } from '../api/types.js';
import { applyFeedDelta, applyFeedSnapshot, feedCodec, feedEntryFromRow, newestFirst } from '../live/topics/feed.js';

const at = (second: number) => timestampFromDate(new Date(Date.UTC(2026, 11, 2, 19, 0, second)));
const iso = (second: number) => new Date(Date.UTC(2026, 11, 2, 19, 0, second)).toISOString();
const entry = (key: string, second: number, more: MessageInitShape<typeof FeedRowSchema> = {}) =>
	create(FeedRowSchema, { key, rowId: BigInt(key.split(':')[1]), type: key.split(':')[0], createdAt: at(second), userId: 'usr_bob', displayName: 'Bob', ...more });
const snapshot = (...entries: ReturnType<typeof entry>[]) => applyFeedSnapshot({ case: 'feed', value: { rows: entries } } as never)!;
const delta = (rows: FeedEntry[], upserts: ReturnType<typeof entry>[], removedKeys: string[] = []) =>
	applyFeedDelta(rows, { case: 'feed', value: { upserts, removedKeys } } as never);

describe('feed topic codec', () => {
	test('a row becomes the REST row: empty strings, empty lists and an unset time are left out', () => {
		const gps = feedEntryFromRow(entry('GPS:812', 5, { location: 'wrld_a:1', worldName: 'A', previousLocation: 'wrld_b:2', timeMs: 3000n, isFavorite: true }));
		expect(gps).toMatchObject({ key: 'GPS:812', type: 'GPS', rowId: 812, createdAt: iso(5), userId: 'usr_bob', location: 'wrld_a:1', worldName: 'A', previousLocation: 'wrld_b:2', time: 3000, isFavorite: true });
		expect(gps.groupName).toBeUndefined();
		expect(gps.bio).toBeUndefined();
		expect(gps.bioLinks).toBeUndefined();
		const online = feedEntryFromRow(entry('Online:3', 6));
		expect([online.time, online.isFavorite]).toEqual([undefined, false]);
		// A time of 0 is a time, not an absent one.
		expect(feedEntryFromRow(entry('Offline:4', 7, { timeMs: 0n })).time).toBe(0);
	});

	test('upstream #45 #908 a bio row keeps its links and an avatar row its urls', () => {
		const bio = feedEntryFromRow(entry('Bio:9', 5, { bio: 'new', previousBio: 'old', bioLinks: ['https://a.test'], previousBioLinks: [] }));
		expect([bio.bio, bio.previousBio, bio.bioLinks, bio.previousBioLinks]).toEqual(['new', 'old', ['https://a.test'], undefined]);
		const avatar = feedEntryFromRow(entry('Avatar:1', 5, { avatarName: 'Cat', ownerId: 'usr_o', currentAvatarThumbnailImageUrl: 'https://t.test/1', previousCurrentAvatarThumbnailImageUrl: 'https://t.test/old' }));
		expect(avatar.previousCurrentAvatarThumbnailImageUrl).toBe('https://t.test/old');
		expect([avatar.avatarName, avatar.ownerId, avatar.currentAvatarThumbnailImageUrl, avatar.previousAvatarName]).toEqual(['Cat', 'usr_o', 'https://t.test/1', undefined]);
	});

	test('the snapshot is the list in the server order; another payload is not this topic', () => {
		expect(snapshot(entry('GPS:2', 9), entry('Status:1', 5)).map((r) => r.key)).toEqual(['GPS:2', 'Status:1']);
		expect(applyFeedSnapshot({ case: 'gameLog', value: { rows: [] } } as never)).toBeUndefined();
		expect(feedCodec.snapshot({ case: undefined } as never)).toBeUndefined();
	});

	test('a delta replaces a row by its key, adds new ones and drops removed ones, newest first', () => {
		const rows = snapshot(entry('GPS:2', 9), entry('Status:1', 5), entry('Bio:7', 3));
		const next = delta(rows, [entry('GPS:2', 9, { displayName: 'Robert' }), entry('Online:8', 12)], ['Bio:7'])!;
		expect(next.map((r) => r.key)).toEqual(['Online:8', 'GPS:2', 'Status:1']);
		expect(next.find((r) => r.key === 'GPS:2')!.displayName).toBe('Robert');
	});

	test('an empty delta returns the same list, and another payload is not this topic', () => {
		const rows = snapshot(entry('GPS:2', 9));
		expect(delta(rows, [])).toBe(rows);
		expect(applyFeedDelta(rows, { case: 'gameLog', value: { upserts: [], removedKeys: [] } } as never)).toBeUndefined();
	});

	test('a tie of time is broken by the higher row id, then the source, as GET feed does', () => {
		const rows = snapshot(entry('Avatar:5', 4), entry('Status:5', 4), entry('GPS:5', 4), entry('GPS:6', 4));
		const sorted = [...rows].sort(newestFirst).map((r) => r.key);
		expect(sorted).toEqual(['GPS:6', 'GPS:5', 'Status:5', 'Avatar:5']);
		expect(delta([], [entry('Avatar:5', 4), entry('GPS:6', 4), entry('Status:5', 4), entry('GPS:5', 4)])!.map((r) => r.key)).toEqual(sorted);
	});
});
