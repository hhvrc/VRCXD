import { api } from '#lib/api/client.js';
import { SvelteMap } from 'svelte/reactivity';
import { getStoredOrFresh } from '#lib/api/stored-or-fresh.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

type Label = { id: string; name: string; imageUrl?: string };
type Lookup = { id: string; account: string; resolve: (label: Label | undefined) => void; reject: (error: unknown) => void };

// A single render can ask for every world and group in a long list. Keep each URL
// small enough for a proxy and read just the labels, without the full group roster.
function labelBatch(refresh = false): (id: string) => Promise<Label | undefined> {
	const pending: Lookup[] = [];
	let running = false;
	const flush = async () => {
		if (running) return;
		running = true;
		try {
			while (pending.length) {
				const nextAccount = refresh ? pending.findIndex((item) => item.account !== pending[0].account) : -1;
				const batch = pending.splice(0, nextAccount < 0 ? 50 : Math.min(nextAccount, 50));
				const ids = batch.map((entry) => entry.id).join(',');
				try {
					const account = batch[0].account;
					const rows = refresh && account !== vrchatAuth.ownerUserId
						? []
						: await api.get<Label[]>('/1/locations/labels', refresh ? { ids, refresh, account } : { ids });
					const labels = new Map(rows.map((row) => [row.id, row]));
					for (const entry of batch) entry.resolve(labels.get(entry.id));
				} catch (error) {
					for (const entry of batch) entry.reject(error);
				}
			}
		} finally {
			running = false;
		}
	};
	return (id) =>
		new Promise((resolve, reject) => {
			pending.push({ id, account: vrchatAuth.ownerUserId, resolve, reject });
			if (!running && pending.length === 1) queueMicrotask(flush);
		});
}

// Each refresh batch can already occupy six VRChat requests. Keep one in flight
// per page, while letting stored labels through on their own queue.
const storedLabel = labelBatch();
const freshLabel = labelBatch(true);

/** A user's name, and their icon or else their avatar's picture. */
async function userLabel(id: string, account: string): Promise<Label> {
	const user = await getStoredOrFresh<Record<string, string>>(`/1/users/${encodeURIComponent(id)}`, account);
	return { id, name: user.displayName, imageUrl: user.userIcon || user.currentAvatarThumbnailImageUrl };
}

// World, group and user names for anything that only has an id, like the original's getWorldName and
// getGroupName. Each id is asked for once, and a name the server has never seen is fetched through it.
class NameCache {
	#names = new SvelteMap<string, string>();
	#images = new SvelteMap<string, string>();
	#asked = new Map<string, Promise<void>>();

	constructor(private readonly source: 'labels' | 'users') {}

	get(id: string | null | undefined): string | undefined {
		if (!id) return undefined;
		const known = this.#names.get(id);
		if (known === undefined) void this.#ask(id);
		return known;
	}

	/** The picture that came with the name: a heading's world thumbnail, and the group icon or creator's picture in an instance's row. */
	image(id: string | null | undefined): string | undefined {
		if (!id) return undefined;
		const known = this.#images.get(id);
		if (known === undefined && !this.#names.has(id)) void this.#ask(id);
		return known;
	}

	/** The name once it is known, for code that needs it now (a notification's text): asked for once, like get. */
	async load(id: string | null | undefined): Promise<string | undefined> {
		if (!id) return undefined;
		const known = this.#names.get(id);
		if (known !== undefined) return known;
		await this.#ask(id);
		return this.#names.get(id);
	}

	#ask(id: string): Promise<void> {
		let asked = this.#asked.get(id);
		if (!asked) {
			asked = this.#fetch(id);
			this.#asked.set(id, asked);
		}
		return asked;
	}

	async #fetch(id: string) {
		try {
			const account = vrchatAuth.ownerUserId;
			const label = this.source === 'users' ? await userLabel(id, account) : await storedLabel(id);
			if (label) {
				this.#keep(label);
				return;
			}
			if (this.source === 'users' || account !== vrchatAuth.ownerUserId) return;
			const fresh = await freshLabel(id);
			if (fresh) this.#keep(fresh);
		} catch {
			// Unknown to VRChat too. Whoever asked keeps showing the id.
		}
	}

	#keep(label: Label) {
		if (label.name) this.#names.set(label.id, label.name);
		if (label.imageUrl) this.#images.set(label.id, label.imageUrl);
	}
}

export const worldNames = new NameCache('labels');
export const groupNames = new NameCache('labels');
export const userNames = new NameCache('users');
