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

/** The snapshot as the whole list, newest first as the server sends it. */
export function applyGameLogSnapshot(payload: TopicSnapshot['payload']): GameLogRow[] | undefined {
	if (payload.case !== 'gameLog') return undefined;
	return payload.value.rows.map(gameLogRowFromEntry);
}

/**
 * The list after a delta: upserts replace a row with its key or add it, removals drop it, and the
 * list stays newest first. A new array whenever anything changed, the same one otherwise.
 */
export function applyGameLogDelta(rows: GameLogRow[], payload: TopicDelta['payload']): GameLogRow[] | undefined {
	if (payload.case !== 'gameLog') return undefined;
	const { upserts, removedKeys } = payload.value;
	if (!upserts.length && !removedKeys.length) return rows;
	const byKey = new Map(rows.map((r) => [r.key, r]));
	for (const key of removedKeys) byKey.delete(key);
	for (const entry of upserts) byKey.set(entry.key, gameLogRowFromEntry(entry));
	return [...byKey.values()].sort(newestFirst);
}

export const gameLogCodec: TopicCodec<GameLogRow[]> = { snapshot: applyGameLogSnapshot, delta: applyGameLogDelta };
