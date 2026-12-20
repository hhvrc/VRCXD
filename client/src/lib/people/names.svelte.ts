import { api } from '#lib/api/client.js';
import { SvelteMap } from 'svelte/reactivity';
import { getStoredOrFresh } from '#lib/api/stored-or-fresh.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

type Label = { id: string; name: string; imageUrl?: string };
type Lookup = { id: string; resolve: (label: Label | undefined) => void; reject: (error: unknown) => void };
const pending: Lookup[] = [];

// A single render can ask for every world and group in a long list. Keep each URL
// small enough for a proxy and read just the labels, without the full group roster.
function labelFor(id: string): Promise<Label | undefined> {
	return new Promise((resolve, reject) => {
		pending.push({ id, resolve, reject });
		if (pending.length === 1) queueMicrotask(flushLabels);
	});
}

function flushLabels() {
	while (pending.length) {
		const batch = pending.splice(0, 50);
		const ids = batch.map((entry) => entry.id).join(',');
		api.get<Label[]>('/1/locations/labels', { ids }).then((rows) => {
			const labels = new Map(rows.map((row) => [row.id, row]));
			for (const entry of batch) entry.resolve(labels.get(entry.id));
		}).catch((error) => {
			for (const entry of batch) entry.reject(error);
		});
	}
}

// World, group and user names for anything that only has an id, like the original's getWorldName and
// getGroupName. Each id is asked for once, and a name the server has never seen is fetched through it.
class NameCache {
	#names = new SvelteMap<string, string>();
	#images = new SvelteMap<string, string>();
	#asked = new Map<string, Promise<void>>();

	constructor(
		private readonly path: string,
		private readonly field = 'name',
		/** Where its picture is, first one that is set: a world's thumbnail, a group's icon, a user's icon or avatar. */
		private readonly imageFields: readonly string[] = ['thumbnailImageUrl']
	) {}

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
		const url = `/1/${this.path}/${encodeURIComponent(id)}`;
		try {
			const account = vrchatAuth.ownerUserId;
			if (this.path !== 'users') {
				const label = await labelFor(id);
				if (label) {
					if (label.name) this.#names.set(id, label.name);
					if (label.imageUrl) this.#images.set(id, label.imageUrl);
					return;
				}
				if (account !== vrchatAuth.ownerUserId) return;
			}
			const found = this.path === 'users'
				? await getStoredOrFresh<Record<string, string>>(url, account)
				: await api.get<Record<string, string>>(url, { refresh: true, account });
			if (found[this.field]) this.#names.set(id, found[this.field]);
			const image = this.imageFields.map((field) => found[field]).find(Boolean);
			if (image) this.#images.set(id, image);
		} catch {
			// Unknown to VRChat too. Whoever asked keeps showing the id.
		}
	}
}

export const worldNames = new NameCache('worlds');
export const groupNames = new NameCache('groups', 'name', ['iconUrl']);
export const userNames = new NameCache('users', 'displayName', ['userIcon', 'currentAvatarThumbnailImageUrl']);
