import { timestampDate } from '@bufbuild/protobuf/wkt';
import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import type { NowPlayingPosition, NowPlayingSpec } from '#lib/gen/vrcx_live_pb.js';

// The original's nowPlaying in the status bar: the last video played in the game's current
// instance, until it leaves or the game closes. Times are in seconds.

/** A ProTV producer's clock (the original's nowPlaying with spec set): the position at a logged time. */
export type NowPlayingClock = { position: number; at: number; speed: number; paused: boolean };

/**
 * What plays: start is when playback began (logged time less the logged position), and a known
 * length gives the progress bar. A ProTV world's nowplaying producers send their own clock,
 * thumbnail and hidden URL instead.
 */
export type NowPlaying = { url: string; name: string; start: number; length: number; clock?: NowPlayingClock; thumbnailUrl?: string; urlHidden?: boolean };

/** The last position a world reported for a video (a seek or resume), kept across reloads of the stored play, which only holds where it started. */
export type Seek = { url: string; start: number; length: number };

const seconds = (at: NonNullable<NowPlayingSpec['loggedAt']>) => timestampDate(at).getTime() / 1000;

/** updateNowPlaying for a spec media: it holds while paused and stops at its length instead of clearing. */
export function clockElapsed(clock: NowPlayingClock, length: number, now: number): number {
	const elapsed = clock.paused ? clock.position : clock.position + (now - clock.at) * clock.speed;
	return Math.max(0, length > 0 ? Math.min(elapsed, length) : elapsed);
}

/** How far it has played: by its clock, or since it started, within its length. */
export function elapsed(playing: NowPlaying | null, now: number): number {
	if (!playing || playing.length <= 0) return 0;
	if (playing.clock) return clockElapsed(playing.clock, playing.length, now);
	return Math.min(playing.length, Math.max(0, now - playing.start));
}

/** The original's updateNowPlaying clears a video past its length; a producer's clock stops there instead. */
export function isOver(playing: NowPlaying | null, now: number): boolean {
	return !!playing && !playing.clock && playing.length > 0 && now - playing.start >= playing.length;
}

/**
 * The newest Location or VideoPlay row of the game log as what plays: a video when the newest is
 * a play, nothing after a move. A seek reported for the same URL moves its start; a seek for
 * another video is forgotten.
 */
export function fromGameLogRow(row: GameLogRow | undefined, seek: Seek | null, now: number): { playing: NowPlaying | null; seek: Seek | null } {
	let playing: NowPlaying | null =
		row?.type === 'VideoPlay' && row.videoUrl
			? {
					url: row.videoUrl,
					name: row.videoName ? (row.displayName ? `${row.videoName} (${row.displayName})` : row.videoName) : '',
					start: Date.parse(row.createdAt) / 1000 - (row.videoPos ?? 0),
					length: row.videoLength ?? 0
				}
			: null;
	if (playing && seek?.url === playing.url) playing = { ...playing, start: seek.start, length: seek.length || playing.length };
	else seek = null;
	return { playing: isOver(playing, now) ? null : playing, seek };
}

/** A producer's media as what plays; null when it was cleared (the stored play is then read again). */
export function applySpec(spec: NowPlayingSpec): NowPlaying | null {
	if (spec.cleared || !spec.loggedAt) return null;
	const at = seconds(spec.loggedAt);
	const clock = { position: spec.position, at, speed: spec.speed || 1, paused: spec.paused };
	return { url: spec.videoUrl, name: spec.name, start: at - spec.position, length: spec.length, clock, thumbnailUrl: spec.thumbnailUrl, urlHidden: spec.urlHidden };
}

/**
 * The original's setNowPlaying for the same URL: a position the world reported moves the start to
 * the logged time less the position. It is kept as the seek for later reloads either way.
 */
export function applyPosition(playing: NowPlaying | null, position: NowPlayingPosition): { playing: NowPlaying | null; seek: Seek } | undefined {
	if (!position.loggedAt) return undefined;
	const seek = { url: position.videoUrl, start: seconds(position.loggedAt) - position.videoPos, length: position.videoLength };
	if (playing?.url !== position.videoUrl) return { playing, seek };
	return { playing: { ...playing, start: seek.start, length: position.videoLength || playing.length }, seek };
}
