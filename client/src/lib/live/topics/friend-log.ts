import { timestampDate } from '@bufbuild/protobuf/wkt';
import type { FriendLogEntry } from '#lib/api/types.js';
import type { FriendLogHistory } from '#lib/gen/vrcx_live_pb.js';
import type { TopicCodec } from '#lib/api/topics.svelte.js';

function entries(history: FriendLogHistory): FriendLogEntry[] {
	return history.rows.map((row) => ({
		key: row.key,
		type: row.type,
		userId: history.userId,
		createdAt: row.createdAt ? timestampDate(row.createdAt).toISOString() : '',
		displayName: row.displayName,
		previousDisplayName: row.previousDisplayName,
		trustLevel: row.trustLevel,
		previousTrustLevel: row.previousTrustLevel,
		friendNumber: row.friendNumber
	}));
}

// As FriendQueries.FriendLogAsync, newest first and then by descending ordinal key.
function newestFirst(a: FriendLogEntry, b: FriendLogEntry) {
	return b.createdAt.localeCompare(a.createdAt) || (a.key < b.key ? 1 : a.key > b.key ? -1 : 0);
}

export const friendLogCodec: TopicCodec<FriendLogEntry[]> = {
	snapshot(payload) {
		if (payload.case === 'friendLog') return payload.value.histories.flatMap(entries).sort(newestFirst);
	},
	delta(rows, payload) {
		if (payload.case !== 'friendLog') return;
		const { upserts, removedUserIds } = payload.value;
		const replaced = new Set([...removedUserIds, ...upserts.map((h) => h.userId)]);
		return [...rows.filter((r) => !replaced.has(r.userId)), ...upserts.flatMap(entries)].sort(newestFirst);
	}
};
