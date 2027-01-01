import { api, ApiError } from '#lib/api/client.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import type { HotWorld, HotWorldFriend, PopularGroup, PopularGroupFriend } from '#lib/api/types.js';

export type HotMode = 'worlds' | 'groups';

/** A row of either ranking. Only worlds have a trend; only groups have friends known to be members. */
export type HotItem = { id: string; name: string; uniqueFriends: number; visitCount: number; memberCount?: number; trend?: HotWorld['trend'] };
export type RankedHotItem = HotItem & { rank: number };
export type HotFriend = { userId: string; displayName: string; visitCount: number; isMember?: boolean };

/**
 * What the original's HotWorlds.vue holds: the top 20 worlds friends moved into over some days, or
 * the 20 groups most of them are in or visited (upstream #1980), and who is behind the row picked. An answer
 * that arrives after the view moved on is dropped, so a slow one cannot fill the other ranking.
 */
export class HotWorldsView {
	mode = $state<HotMode>('worlds');
	days = $state(30);
	items = $state<HotItem[]>([]);
	loading = $state(true);
	error = $state('');
	selected = $state<RankedHotItem | null>(null);
	friends = $state<HotFriend[]>([]);
	loadingFriends = $state(false);
	#load = 0;
	#pick = 0;

	readonly columns = $derived.by(() => {
		const ranked = this.items.map((item, i) => ({ ...item, rank: i + 1 }));
		const mid = Math.ceil(ranked.length / 2);
		return [ranked.slice(0, mid), ranked.slice(mid)];
	});

	setMode(mode: HotMode) {
		if (mode === this.mode) return;
		this.mode = mode;
		// The rows of the other ranking are not this one's while it loads.
		this.items = [];
		return this.load();
	}

	setDays(days: number) {
		this.days = days;
		return this.load();
	}

	async load() {
		const load = ++this.#load;
		this.close();
		this.loading = true;
		this.error = '';
		try {
			const items = this.mode === 'groups' ? await popularGroups(this.days) : await hotWorlds(this.days);
			if (load === this.#load) this.items = items;
		} catch (err) {
			if (load !== this.#load) return;
			this.items = [];
			this.error = ApiError.from(err).message;
		} finally {
			if (load === this.#load) this.loading = false;
		}
	}

	async open(item: RankedHotItem) {
		const pick = ++this.#pick;
		this.selected = item;
		this.friends = [];
		this.loadingFriends = true;
		const id = encodeURIComponent(item.id);
		try {
			const friends = this.mode === 'groups'
				? await api.get<PopularGroupFriend[]>(ownPath(`/popular-groups/${id}/friends`), { days: this.days })
				: await api.get<HotWorldFriend[]>(ownPath(`/hot-worlds/${id}/friends`), { days: this.days });
			if (pick === this.#pick) this.friends = friends;
		} catch {
			if (pick === this.#pick) this.friends = [];
		} finally {
			if (pick === this.#pick) this.loadingFriends = false;
		}
	}

	close() {
		this.#pick++;
		this.selected = null;
		this.friends = [];
		this.loadingFriends = false;
	}
}

async function hotWorlds(days: number): Promise<HotItem[]> {
	const worlds = await api.get<HotWorld[]>(ownPath('/hot-worlds'), { days, limit: 20 });
	return worlds.map((w) => ({ id: w.worldId, name: w.worldName, uniqueFriends: w.uniqueFriends, visitCount: w.visitCount, trend: w.trend }));
}

async function popularGroups(days: number): Promise<HotItem[]> {
	const groups = await api.get<PopularGroup[]>(ownPath('/popular-groups'), { days, limit: 20 });
	return groups.map((g) => ({ id: g.groupId, name: g.groupName, uniqueFriends: g.uniqueFriends, visitCount: g.visitCount, memberCount: g.memberCount }));
}
