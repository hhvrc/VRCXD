import { describe, expect, test } from 'vitest';
import { create, type MessageInitShape } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import { GameLogRowSchema } from '../gen/vrcx_live_pb.js';
import type { GameLogRow } from '../activity/game-log-sessions.js';
import { applyGameLogDelta, applyGameLogSnapshot, gameLogRowFromEntry, type GameLogState } from '../live/topics/game-log.js';
import { gameLogRowMatches, mergeGameLog, type GameLogQuery } from '../activity/game-log-view.js';

const at = (second: number) => timestampFromDate(new Date(Date.UTC(2026, 11, 2, 19, 0, second)));
const iso = (second: number) => new Date(Date.UTC(2026, 11, 2, 19, 0, second)).toISOString();
const entry = (key: string, second: number, more: MessageInitShape<typeof GameLogRowSchema> = {}) =>
	create(GameLogRowSchema, { key, id: BigInt(key.split(':')[1]), type: key.split(':')[0], createdAt: at(second), ...more });
const snapshot = (...entries: ReturnType<typeof entry>[]) => applyGameLogSnapshot({ case: 'gameLog', value: { rows: entries } } as never)!.rows;
const delta = (rows: GameLogRow[], upserts: ReturnType<typeof entry>[], removedKeys: string[] = []) =>
	applyGameLogDelta({ rows, currentVideoPlay: undefined }, { case: 'gameLog', value: { upserts, removedKeys } } as never)?.rows;
const video = (key: string, second: number) => entry(key, second, { videoUrl: `https://example.test/${key}`, videoName: key, videoPos: 3, videoLength: 100 });
const stateOf = (rows: ReturnType<typeof entry>[], currentVideoPlay?: ReturnType<typeof entry>) => applyGameLogSnapshot({ case: 'gameLog', value: { rows, currentVideoPlay } } as never)!;
const deltaOf = (state: GameLogState, value: Record<string, unknown>) => applyGameLogDelta(state, { case: 'gameLog', value: { upserts: [], removedKeys: [], ...value } } as never)!;
const row = (key: string, second: number, more: Partial<GameLogRow> = {}): GameLogRow => ({
	key,
	id: Number(key.split(':')[1]),
	type: key.split(':')[0],
	createdAt: iso(second),
	isFriend: false,
	isFavorite: false,
	...more
});
const all: GameLogQuery = { types: [], vip: false, search: '' };

// The topic's payloads as the rows GET game-log returns.
describe('game log topic codec', () => {
	test('an entry becomes the REST row: empty strings and unset numbers are left out', () => {
		const left = gameLogRowFromEntry(
			entry('OnPlayerLeft:42', 5, { location: 'wrld_a:1', userId: 'usr_bob', displayName: 'Bob', timeMs: 3000n, isFriend: true })
		);
		expect(left).toEqual({
			key: 'OnPlayerLeft:42',
			id: 42,
			type: 'OnPlayerLeft',
			createdAt: iso(5),
			location: 'wrld_a:1',
			worldId: undefined,
			worldName: undefined,
			groupName: undefined,
			userId: 'usr_bob',
			displayName: 'Bob',
			timeMs: 3000,
			videoUrl: undefined,
			videoName: undefined,
			videoId: undefined,
			videoPos: undefined,
			videoLength: undefined,
			resourceUrl: undefined,
			data: undefined,
			message: undefined,
			instanceId: undefined,
			isFriend: true,
			isFavorite: false
		});
		const video = gameLogRowFromEntry(entry('VideoPlay:7', 6, { videoUrl: 'https://example.test/v', videoPos: 0, videoLength: 212.5 }));
		expect([video.videoUrl, video.videoPos, video.videoLength, video.timeMs]).toEqual(['https://example.test/v', 0, 212.5, undefined]);
	});

	test('the snapshot is the list as sent, and a payload of another topic is not this one', () => {
		expect(snapshot(entry('Event:2', 2), entry('Location:1', 1)).map((r) => r.key)).toEqual(['Event:2', 'Location:1']);
		expect(applyGameLogSnapshot({ case: 'notifications', value: { notifications: [] } } as never)).toBeUndefined();
		expect(applyGameLogDelta({ rows: [], currentVideoPlay: undefined }, { case: 'notifications', value: { upserts: [], removedIds: [] } } as never)).toBeUndefined();
	});

	test('a delta adds new rows newest first, replaces a changed one and drops a removed one', () => {
		const rows = snapshot(entry('OnPlayerJoined:3', 3, { displayName: 'Bob' }), entry('Location:1', 1));
		const next = delta(rows, [entry('OnPlayerLeft:3', 9, { timeMs: 6000n }), entry('Location:1', 1, { timeMs: 10_000n })], ['OnPlayerJoined:3'])!;
		expect(next.map((r) => r.key)).toEqual(['OnPlayerLeft:3', 'Location:1']);
		expect(next.find((r) => r.key === 'Location:1')?.timeMs).toBe(10_000);
		// Rows of one second keep the order REST gives them: by key.
		const same = delta(next, [entry('Event:8', 9)])!;
		expect(same.map((r) => r.key)).toEqual(['Event:8', 'OnPlayerLeft:3', 'Location:1']);
	});

	test('the snapshot carries the video that plays, which can be older than every row it holds', () => {
		const state = stateOf([entry('Event:9', 9)], video('VideoPlay:1', 1));
		expect(state.rows.map((r) => r.key)).toEqual(['Event:9']);
		expect(state.currentVideoPlay).toMatchObject({ key: 'VideoPlay:1', videoUrl: 'https://example.test/VideoPlay:1', videoPos: 3, videoLength: 100 });
		expect(stateOf([entry('Event:9', 9)]).currentVideoPlay).toBeUndefined();
	});

	test('a delta with current_video_play replaces the video, unset row means nothing plays, and without it the video stays', () => {
		const state = stateOf([entry('Event:9', 9)], video('VideoPlay:1', 1));
		const next = deltaOf(state, { currentVideoPlay: { row: video('VideoPlay:2', 10) }, upserts: [video('VideoPlay:2', 10)] });
		expect(next.currentVideoPlay?.key).toBe('VideoPlay:2');
		expect(next.rows.map((r) => r.key)).toEqual(['VideoPlay:2', 'Event:9']);
		// A row of another kind (a player joining) says nothing about the video: it is the same row.
		const joined = deltaOf(next, { upserts: [entry('OnPlayerJoined:11', 11)] });
		expect(joined.currentVideoPlay).toBe(next.currentVideoPlay);
		// The account moved on: a Location is newer, the delta sets the video to none.
		const moved = deltaOf(joined, { currentVideoPlay: {}, upserts: [entry('Location:12', 12)] });
		expect(moved.currentVideoPlay).toBeUndefined();
		expect(moved.rows[0].key).toBe('Location:12');
	});

	test('a delta that changes only the video keeps the rows array, and one that changes nothing keeps the state', () => {
		const state = stateOf([entry('Event:9', 9)], video('VideoPlay:1', 1));
		const next = deltaOf(state, { currentVideoPlay: { row: video('VideoPlay:1', 1) } });
		expect(next.rows).toBe(state.rows);
		expect(next).not.toBe(state);
		expect(deltaOf(state, {})).toBe(state);
	});

	test('an empty delta keeps the same list', () => {
		const rows = snapshot(entry('Location:1', 1));
		expect(delta(rows, [])).toBe(rows);
	});
});

// The Game Log page's table: REST's rows with the topic's laid over them.
describe('game log view', () => {
	// Favorite-only views should retain the room around a favorite's arrivals and departures.
	test('upstream #1015 #1023 a row matches the types picked, and with vip only rows of favorites or of no user', () => {
		expect(gameLogRowMatches(row('Event:1', 1), all)).toBe(true);
		expect(gameLogRowMatches(row('Event:1', 1), { ...all, types: ['Location'] })).toBe(false);
		expect(gameLogRowMatches(row('OnPlayerJoined:2', 1), { ...all, vip: true })).toBe(false);
		expect(gameLogRowMatches(row('OnPlayerJoined:2', 1, { isFavorite: true }), { ...all, vip: true })).toBe(true);
		expect(gameLogRowMatches(row('OnPlayerLeft:4', 1, { isFriend: true }), { ...all, vip: true })).toBe(false);
		expect(gameLogRowMatches(row('OnPlayerLeft:5', 1, { isFavorite: true }), { ...all, vip: true })).toBe(true);
		for (const type of ['Location', 'Event', 'StringLoad', 'ImageLoad']) expect(gameLogRowMatches(row(`${type}:3`, 1), { ...all, vip: true })).toBe(true);
	});

	test('a row the topic sends shows up at the top without REST being read again', () => {
		const rest = [row('Location:1', 1)];
		const live = [row('OnPlayerJoined:2', 5), row('Location:1', 1)];
		expect(mergeGameLog(live, rest, all, 500).map((r) => r.key)).toEqual(['OnPlayerJoined:2', 'Location:1']);
	});

	test('the topic replaces what REST read of a row, and drops a row of its time that it no longer has', () => {
		const rest = [row('Event:3', 3), row('Location:1', 1, { timeMs: undefined }), row('Event:0', 0)];
		const live = [row('Location:1', 1, { timeMs: 9000 })];
		// Event:3 is newer than the topic's oldest row and it does not have it: hidden since.
		expect(mergeGameLog(live, rest, all, 500).map((r) => [r.key, r.timeMs])).toEqual([
			['Location:1', 9000],
			['Event:0', undefined]
		]);
	});

	test('the topic is filtered as REST filtered, and what is older than it stays as read', () => {
		const query = { ...all, types: ['OnPlayerJoined'] };
		const rest = [row('OnPlayerJoined:1', 1)];
		const live = [row('Event:5', 5), row('OnPlayerJoined:4', 4), row('Location:2', 2)];
		expect(mergeGameLog(live, rest, query, 500).map((r) => r.key)).toEqual(['OnPlayerJoined:4', 'OnPlayerJoined:1']);
	});

	test('the table holds at most the limit, and while a search is typed it is what REST found', () => {
		const live = [row('Event:3', 3), row('Event:2', 2)];
		expect(mergeGameLog(live, [], all, 1).map((r) => r.key)).toEqual(['Event:3']);
		const found = [row('Event:1', 1)];
		expect(mergeGameLog(live, found, { ...all, search: 'needle' }, 500)).toEqual(found);
		expect(mergeGameLog([], found, all, 500)).toEqual(found);
	});
});
