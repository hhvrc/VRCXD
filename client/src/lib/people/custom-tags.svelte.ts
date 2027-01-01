import { SvelteMap } from 'svelte/reactivity';
import { accountPath, api } from '#lib/api/client.js';
import { onLiveEvent, onReconnect } from '#lib/api/live.svelte.js';
import { applyTagChange, tagsFromRows, type CustomTag, type CustomTagChange, type CustomTagRow } from '#lib/people/custom-tags.js';

// The account's custom user tags: read once per account, then kept current by CustomTagChanged.
const byAccount = new SvelteMap<string, SvelteMap<string, CustomTag>>();
const pending = new Map<string, CustomTagChange[]>();
const stale = new Set<string>();

async function load(accountId: string) {
	// A tag can arrive between the server's read and the reply. Replay those changes
	// over the snapshot, and ignore replies from before a reconnect.
	const changes: CustomTagChange[] = [];
	pending.set(accountId, changes);
	try {
		const rows = await api.get<CustomTagRow[]>(accountPath(accountId, '/custom-tags'));
		if (pending.get(accountId) !== changes) return;
		const tags = new SvelteMap(tagsFromRows(rows));
		for (const change of changes) applyTagChange(tags, change);
		stale.delete(accountId);
		byAccount.set(accountId, tags);
	} catch (err) {
		if (pending.get(accountId) === changes) stale.add(accountId);
		console.error('Failed to read custom tags:', err);
	} finally {
		if (pending.get(accountId) === changes) pending.delete(accountId);
	}
}

onReconnect(() => {
	for (const id of new Set([...byAccount.keys(), ...pending.keys()])) void load(id);
});

/** The user's tag for this account, if a program gave one; loads the account's tags on first use. */
export function customTag(accountId: string, userId: string): CustomTag | undefined {
	const tags = byAccount.get(accountId);
	if ((!tags || stale.has(accountId)) && !pending.has(accountId)) void load(accountId);
	return tags?.get(userId);
}

onLiveEvent((event) => {
	if (event.event.case !== 'customTag') return;
	const change = event.event.value;
	const tags = byAccount.get(change.accountId);
	pending.get(change.accountId)?.push(change);
	if (tags) applyTagChange(tags, change);
});

/** The original's SendIpc ShowUserDialog: programs on the account's PC pipe learn which user is shown. */
export function announceUserDialog(accountId: string, userId: string) {
	void api.post(accountPath(accountId, '/desktop/ipc/user-dialog'), { userId }).catch(() => {});
}
