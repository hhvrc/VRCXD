import { accountPath, api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { MetadataCache, searchRows, type SearchRow } from '#lib/content/screenshot-search.js';
import type { SearchType } from '#lib/content/screenshot-metadata.js';

type Photo = { path: string; size: number; modifiedMs: number; metadata?: string };
type Listing = { files: Photo[]; more: boolean };
type Chunk = { size: number; data: string };

const bytes = (data: string) => Uint8Array.from(atob(data), (c) => c.charCodeAt(0));
const name = (path: string) => path.split('/').at(-1)!;

// A session belongs to the account that opened it. In particular, a later chunk
// must never be requested from the next account's PC.
export class AgentPhotos {
	readonly #account = vrchatAuth.ownerUserId;
	readonly #cache = new MetadataCache();
	#closed = false;

	close() {
		this.#closed = true;
	}

	#check() {
		if (this.#closed || !this.#account || this.#account !== vrchatAuth.ownerUserId) throw new DOMException('Photos closed', 'AbortError');
	}

	async #read<T>(body: object) {
		this.#check();
		const result = await api.post<T>(accountPath(this.#account, '/agent/photos'), body);
		this.#check();
		return result;
	}

	async *#pages(metadataOnly: boolean) {
		let after = '';
		for (;;) {
			const { files, more } = await this.#read<Listing>({ after, metadataOnly });
			yield files;
			if (!more) return;
			const cursor = files.at(-1)?.path;
			if (!cursor || cursor === after) throw new Error('Photo cursor did not advance');
			after = cursor;
		}
	}

	async list() {
		const entries = [];
		for await (const page of this.#pages(false)) {
			for (const photo of page) entries.push({
				path: photo.path, modifiedMs: photo.modifiedMs,
				handle: { name: name(photo.path), getFile: () => this.#file(photo) }
			});
		}
		return entries;
	}

	async #file(photo: Photo) {
		const { path, modifiedMs, size } = photo;
		if (!Number.isSafeInteger(size) || size <= 0 || size > 128 * 1024 * 1024) throw new Error('Invalid photo size');
		const parts: BlobPart[] = [];
		for (let offset = 0; offset < size;) {
			const chunk = await this.#read<Chunk>({ relativePath: path, modifiedMs, offset });
			const part = bytes(chunk.data);
			if (chunk.size !== size || !part.length || offset + part.length > size) throw new Error('Photo changed during download');
			parts.push(part);
			offset += part.length;
		}
		return new File(parts, name(path), { type: 'image/png', lastModified: modifiedMs });
	}

	async search(query: string, type: SearchType, format: (date: number) => string, current: () => boolean) {
		const found: SearchRow[] = [];
		for await (const page of this.#pages(true)) {
			if (!current()) return [];
			const entries = page.map((photo) => ({
				path: photo.path,
				getFile: async () => new File([bytes(photo.metadata!)], name(photo.path), { lastModified: photo.modifiedMs })
			}));
			found.push(...await searchRows(entries, query, type, this.#cache, format));
			if (!current()) return [];
		}
		return found;
	}
}
