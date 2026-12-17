import { accountPath, api, stopSharingGets } from '#lib/api/client.js';
import type { PlayerModeration } from '#lib/api/types.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

// Your blocks and mutes, shared by the notifications (the original's cachedPlayerModerations, read
// again after a minute) and the user dialog, so opening a few profiles or a busy instance's joins
// don't each read the whole list. Changing one here forgets the copy, so the next read is fresh.
const MAX_AGE_MS = 60_000;

let cache: { owner: string; at: number; list: PlayerModeration[] } | undefined;
let loading: { owner: string; promise: Promise<PlayerModeration[]> } | undefined;

export async function playerModerations(maxAgeMs = MAX_AGE_MS): Promise<PlayerModeration[]> {
	const owner = vrchatAuth.ownerUserId;
	if (!owner) return [];
	moderationChannel();
	if (cache?.owner === owner && Date.now() - cache.at < maxAgeMs) return cache.list;
	if (loading?.owner === owner) return loading.promise;
	const promise = api
		.get<PlayerModeration[]>(accountPath(owner, '/moderations'))
		.then((list) => {
			if (loading?.promise === promise && owner === vrchatAuth.ownerUserId) cache = { owner, at: Date.now(), list };
			return list;
		})
		.finally(() => {
			if (loading?.promise === promise) loading = undefined;
		});
	loading = { owner, promise };
	return promise;
}

// Share only invalidations between tabs. Each tab reads its own account's stored rows.
const listeners = new Set<() => void>();
let channel: BroadcastChannel | undefined;

function moderationChannel() {
	if (!channel && typeof window !== 'undefined' && window.BroadcastChannel) {
		channel = new window.BroadcastChannel('vrcxd-player-moderations');
		channel.onmessage = ({ data }) => {
			if (typeof data !== 'string') return;
			// A write in another tab did not clear this tab's in-flight GETs.
			if (data === vrchatAuth.ownerUserId) stopSharingGets();
			invalidate(data);
		};
	}
	return channel;
}

export function onModerationChange(listener: () => void): () => void {
	moderationChannel();
	listeners.add(listener);
	return () => listeners.delete(listener);
}

function invalidate(owner: string) {
	if (cache?.owner === owner) cache = undefined;
	if (loading?.owner === owner) loading = undefined;
	if (owner === vrchatAuth.ownerUserId) for (const notify of listeners) notify();
}

export function forgetPlayerModerations(owner = vrchatAuth.ownerUserId) {
	invalidate(owner);
	moderationChannel()?.postMessage(owner);
}
