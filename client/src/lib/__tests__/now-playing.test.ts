import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { describe, expect, test } from 'vitest';
import type { GameLogRow } from '../activity/game-log-sessions.js';
import { applyPosition, applySpec, clockElapsed, elapsed, fromGameLogRow, isOver } from '../activity/now-playing.js';
import { NowPlayingPositionSchema, NowPlayingSpecSchema } from '../gen/vrcx_live_pb.js';

const at = (seconds: number) => timestampFromMs(seconds * 1000);
const play = (fields: Partial<GameLogRow>): GameLogRow =>
	({ type: 'VideoPlay', createdAt: new Date(100_000).toISOString(), videoUrl: 'https://youtu.be/a', videoName: 'Song', displayName: 'usr_a name', videoPos: 10, videoLength: 200, ...fields }) as GameLogRow;

// The original's nowPlaying in the status bar.
describe('now playing from the game log', () => {
	test('the newest play is what plays, started at its logged time less its position', () => {
		const { playing, seek } = fromGameLogRow(play({}), null, 120);

		expect(playing).toEqual({ url: 'https://youtu.be/a', name: 'Song (usr_a name)', start: 90, length: 200 });
		expect(seek).toBeNull();
	});

	test('a move after the play, or no rows, is nothing playing', () => {
		expect(fromGameLogRow({ type: 'Location', createdAt: '' } as GameLogRow, null, 0).playing).toBeNull();
		expect(fromGameLogRow(undefined, null, 0).playing).toBeNull();
	});

	test('a seek for the same video moves its start; one for another video is forgotten', () => {
		const same = fromGameLogRow(play({}), { url: 'https://youtu.be/a', start: 50, length: 0 }, 120);
		expect(same.playing).toMatchObject({ start: 50, length: 200 });
		expect(same.seek).not.toBeNull();

		expect(fromGameLogRow(play({}), { url: 'https://youtu.be/b', start: 50, length: 0 }, 120).seek).toBeNull();
	});

	test('a video past its length is cleared', () => {
		expect(fromGameLogRow(play({}), null, 300).playing).toBeNull();
	});
});

describe('now playing from the live events', () => {
	test("a producer's media runs on its own clock and is never cleared at its length", () => {
		const playing = applySpec(create(NowPlayingSpecSchema, { accountId: 'usr_me', videoUrl: 'https://example.com/v', name: 'Show', length: 100, speed: 0, position: 30, loggedAt: at(1000), urlHidden: true }));

		expect(playing).toMatchObject({ url: 'https://example.com/v', name: 'Show', start: 970, length: 100, urlHidden: true, clock: { position: 30, at: 1000, speed: 1, paused: false } });
		expect(elapsed(playing, 1010)).toBe(40);
		expect(isOver(playing, 5000)).toBe(false);
	});

	test('a cleared producer is nothing playing', () => {
		expect(applySpec(create(NowPlayingSpecSchema, { accountId: 'usr_me', cleared: true, loggedAt: at(1000) }))).toBeNull();
	});

	test('a position for the video playing moves its start, and is kept as the seek', () => {
		const playing = { url: 'https://youtu.be/a', name: '', start: 90, length: 200 };
		const applied = applyPosition(playing, create(NowPlayingPositionSchema, { accountId: 'usr_me', videoUrl: 'https://youtu.be/a', videoPos: 60, videoLength: 0, loggedAt: at(200) }));

		expect(applied?.playing).toEqual({ ...playing, start: 140 });
		expect(applied?.seek).toEqual({ url: 'https://youtu.be/a', start: 140, length: 0 });
	});

	test('a position for another video changes nothing but the seek', () => {
		const playing = { url: 'https://youtu.be/a', name: '', start: 90, length: 200 };
		const applied = applyPosition(playing, create(NowPlayingPositionSchema, { videoUrl: 'https://youtu.be/b', videoPos: 5, videoLength: 50, loggedAt: at(200) }));

		expect(applied?.playing).toBe(playing);
		expect(applied?.seek).toEqual({ url: 'https://youtu.be/b', start: 195, length: 50 });
	});
});

describe('a ProTV producer clock', () => {
	test('runs at its speed, holds while paused and stops at the length', () => {
		const clock = { position: 10, at: 100, speed: 2, paused: false };
		expect(clockElapsed(clock, 200, 105)).toBe(20);
		expect(clockElapsed({ ...clock, paused: true }, 200, 150)).toBe(10);
		expect(clockElapsed(clock, 30, 200)).toBe(30);
		expect(clockElapsed(clock, 0, 110)).toBe(30);
	});
});
