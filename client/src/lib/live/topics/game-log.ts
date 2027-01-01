import { timestampDate } from '@bufbuild/protobuf/wkt';
import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import type { GameLogRow as GameLogEntry, TopicDelta, TopicSnapshot } from '#lib/gen/vrcx_live_pb.js';
import type { TopicCodec } from '#lib/api/topics.svelte.js';

// The "game_log" topic's payloads as the rows GET game-log returns, so the Game Log page and the
// dashboard's widget read the same rows whichever way they came. The topic carries the account's
// newest rows of every type, unfiltered; filtered, searched and older rows are only on REST. Pure:
// game-log.svelte.ts is the store around it.

export const GAME_LOG_TOPIC = 'game_log';

const text = (value: string) => (value === '' ? undefined : value);

/** One row as GET game-log returns it: what the server leaves out (null) is left out here too. */
export function gameLogRowFromEntry(e: GameLogEntry): GameLogRow {
	return {
		key: e.key,
		id: Number(e.id),
		type: e.type,
		createdAt: e.createdAt ? timestampDate(e.createdAt).toISOString() : '',
		location: text(e.location),
		worldId: text(e.worldId),
		worldName: text(e.worldName),
		groupName: text(e.groupName),
		userId: text(e.userId),
		displayName: text(e.displayName),
		timeMs: e.timeMs === undefined ? undefined : Number(e.timeMs),
		videoUrl: text(e.videoUrl),
		videoName: text(e.videoName),
		videoId: text(e.videoId),
		videoPos: e.videoPos,
		videoLength: e.videoLength,
		resourceUrl: text(e.resourceUrl),
		data: text(e.data),
		message: text(e.message),
		instanceId: text(e.instanceId),
		isFriend: e.isFriend,
		isFavorite: e.isFavorite
	};
}

/** Newest first, then by key: the order GET game-log lists them in. */
export function newestFirst(a: GameLogRow, b: GameLogRow): number {
	const byTime = (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0);
	return byTime !== 0 ? byTime : a.key < b.key ? -1 : a.key > b.key ? 1 : 0;
}

/**
 * What the topic holds: the newest rows, and the video Now Playing shows. The video is state of its
 * own because it can be older than the rows (a long video's play falls out of the newest 500).
 */
export type GameLogState = {
	rows: GameLogRow[];
	/**
	 * The newest Location or VideoPlay row, when it is a VideoPlay: what GET game-log?types=Location,VideoPlay&limit=1
	 * answered. Unset when nothing plays (the account moved on, or there is no such row).
	 */
	currentVideoPlay: GameLogRow | undefined;
};

/** The snapshot as the whole state, the rows newest first as the server sends them. */
export function applyGameLogSnapshot(payload: TopicSnapshot['payload']): GameLogState | undefined {
	if (payload.case !== 'gameLog') return undefined;
	const { rows, currentVideoPlay } = payload.value;
	return { rows: rows.map(gameLogRowFromEntry), currentVideoPlay: currentVideoPlay ? gameLogRowFromEntry(currentVideoPlay) : undefined };
}

/**
 * The state after a delta: upserts replace a row with its key or add it, removals drop it, and the
 * rows stay newest first; a current_video_play in it replaces the video (its row unset: nothing
 * plays), and one not in it leaves the video as it was. Each of the two is the same object when it
 * did not change, and so is the state when neither did.
 */
export function applyGameLogDelta(state: GameLogState, payload: TopicDelta['payload']): GameLogState | undefined {
	if (payload.case !== 'gameLog') return undefined;
	const { upserts, removedKeys, currentVideoPlay } = payload.value;
	let rows = state.rows;
	if (upserts.length || removedKeys.length) {
		const byKey = new Map(rows.map((r) => [r.key, r]));
		for (const key of removedKeys) byKey.delete(key);
		for (const entry of upserts) byKey.set(entry.key, gameLogRowFromEntry(entry));
		rows = [...byKey.values()].sort(newestFirst);
	}
	const video = currentVideoPlay ? (currentVideoPlay.row ? gameLogRowFromEntry(currentVideoPlay.row) : undefined) : state.currentVideoPlay;
	return rows === state.rows && video === state.currentVideoPlay ? state : { rows, currentVideoPlay: video };
}

export const gameLogCodec: TopicCodec<GameLogState> = { snapshot: applyGameLogSnapshot, delta: applyGameLogDelta };
