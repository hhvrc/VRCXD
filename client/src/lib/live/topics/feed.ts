import { timestampDate } from '@bufbuild/protobuf/wkt';
import type { FeedRow, TopicDelta, TopicSnapshot } from '#lib/gen/vrcx_live_pb.js';
import type { TopicCodec } from '#lib/api/topics.svelte.js';
import type { FeedEntry, FeedType } from '#lib/api/types.js';

// The "feed" topic's payloads as the rows GET feed returns, so the Feed page and the dashboard's
// widget read the same rows whichever way they came. The topic carries the account's newest rows
// of every type, unfiltered; older rows are only on REST, and the page filters the rest here
// (feed-view.ts). Pure: feed.svelte.ts is the store around it.

export const FEED_TOPIC = 'feed';

const text = (value: string) => (value === '' ? undefined : value);
const links = (value: string[]) => (value.length === 0 ? undefined : [...value]);

/** One row as GET feed returns it: what the server leaves out is left out here too. */
export function feedEntryFromRow(r: FeedRow): FeedEntry {
	return {
		key: r.key,
		type: r.type as FeedType,
		rowId: Number(r.rowId),
		createdAt: r.createdAt ? timestampDate(r.createdAt).toISOString() : '',
		userId: r.userId,
		displayName: r.displayName,
		location: text(r.location),
		worldName: text(r.worldName),
		groupName: text(r.groupName),
		previousLocation: text(r.previousLocation),
		previousWorldName: text(r.previousWorldName),
		time: r.timeMs === undefined ? undefined : Number(r.timeMs),
		status: text(r.status),
		statusDescription: text(r.statusDescription),
		previousStatus: text(r.previousStatus),
		previousStatusDescription: text(r.previousStatusDescription),
		bio: text(r.bio),
		previousBio: text(r.previousBio),
		bioLinks: links(r.bioLinks),
		previousBioLinks: links(r.previousBioLinks),
		ownerId: text(r.ownerId),
		previousOwnerId: text(r.previousOwnerId),
		avatarName: text(r.avatarName),
		previousAvatarName: text(r.previousAvatarName),
		currentAvatarImageUrl: text(r.currentAvatarImageUrl),
		currentAvatarThumbnailImageUrl: text(r.currentAvatarThumbnailImageUrl),
		previousCurrentAvatarImageUrl: text(r.previousCurrentAvatarImageUrl),
		previousCurrentAvatarThumbnailImageUrl: text(r.previousCurrentAvatarThumbnailImageUrl),
		isFavorite: r.isFavorite
	};
}

/** The order of the sources on a tie, as the server's FeedService.SourceOf. */
const source = (type: string) => (type === 'Status' ? 2 : type === 'Bio' ? 1 : type === 'Avatar' ? 0 : 3);

/** Newest first, then the higher row id, then the source: the order GET feed lists them in. */
export function newestFirst(a: FeedEntry, b: FeedEntry): number {
	const byTime = (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0);
	if (byTime !== 0) return byTime;
	return b.rowId - a.rowId || source(b.type) - source(a.type);
}

/** The snapshot as the whole list, newest first as the server sends it. */
export function applyFeedSnapshot(payload: TopicSnapshot['payload']): FeedEntry[] | undefined {
	if (payload.case !== 'feed') return undefined;
	return payload.value.rows.map(feedEntryFromRow);
}

/**
 * The list after a delta: upserts replace a row with its key or add it, removals drop it, and the
 * list stays newest first. A new array whenever anything changed, the same one otherwise.
 */
export function applyFeedDelta(rows: FeedEntry[], payload: TopicDelta['payload']): FeedEntry[] | undefined {
	if (payload.case !== 'feed') return undefined;
	const { upserts, removedKeys } = payload.value;
	if (!upserts.length && !removedKeys.length) return rows;
	const byKey = new Map(rows.map((r) => [r.key, r]));
	for (const key of removedKeys) byKey.delete(key);
	for (const row of upserts) byKey.set(row.key, feedEntryFromRow(row));
	return [...byKey.values()].sort(newestFirst);
}

export const feedCodec: TopicCodec<FeedEntry[]> = { snapshot: applyFeedSnapshot, delta: applyFeedDelta };
