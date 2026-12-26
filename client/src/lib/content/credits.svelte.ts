import { SvelteMap } from 'svelte/reactivity';
import { accountPath, api } from '#lib/api/client.js';
import { onLiveEvent, onReconnect } from '#lib/api/live.svelte.js';

// The original's currentUserCredits: the account's VRC Credits balance, read on demand
// (getVRChatCredits) and kept current by VRChat's economy-update.
export const credits = new SvelteMap<string, number | null>();

// A purchase read also returns the balance. Neither response may undo a newer
// economy update or refill a cache cleared after a missed event.
const reads = new Map<string, symbol>();

export function balanceReader(accountId: string) {
	const token = Symbol();
	reads.set(accountId, token);
	return (balance?: number | null) => {
		if (reads.get(accountId) !== token) return;
		reads.delete(accountId);
		credits.set(accountId, balance ?? null);
	};
}

onReconnect(() => {
	reads.clear();
	// Only a visible self profile will ask for its balance again.
	credits.clear();
});

/** Asks VRChat for the account's balance again. */
export async function refreshCredits(accountId: string) {
	const accept = balanceReader(accountId);
	try {
		const result = await api.get<{ balance?: number | null }>(accountPath(accountId, '/economy/balance'));
		accept(result.balance);
	} catch (err) {
		console.error('Failed to read VRChat credits:', err);
	}
}

onLiveEvent((event) => {
	if (event.event.case !== 'credits') return;
	const { accountId, balance } = event.event.value;
	reads.delete(accountId);
	credits.set(accountId, balance === undefined ? null : Number(balance));
});
