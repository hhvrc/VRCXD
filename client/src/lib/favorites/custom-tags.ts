import type { FavoriteKind } from '#lib/people/favorite-cards.js';
import { readSetting } from '#lib/settings/settings-storage.js';

// Upstream #1165. One set per target across local groups and VRChat favorites.
export function tagKey(owner: string, type: FavoriteKind) {
	return `vrcxd.favoriteTags.${owner}.${type}`;
}

export function parseTags(input: string): string[] {
	const unique = new Map<string, string>();
	for (const part of input.split(',')) {
		const tag = part.trim().replace(/^#+/, '').trim();
		if (tag && !unique.has(tag.toLowerCase())) unique.set(tag.toLowerCase(), tag);
	}
	return [...unique.values()];
}

export function readTags(key: string): Map<string, string[]> {
	const raw = readSetting<unknown>(key, {});
	const result = new Map<string, string[]>();
	if (raw && typeof raw === 'object') {
		for (const [id, tags] of Object.entries(raw)) {
			if (Array.isArray(tags) && tags.every((tag) => typeof tag === 'string')) result.set(id, tags);
		}
	}
	return result;
}

// Older browsers kept labels locally. Reading them must never send them to the server.
// Saving a target explicitly moves only its labels to the account.
export function forgetLocalTags(key: string, id: string) {
	const current = readTags(key);
	if (!current.delete(id)) return;
	if (current.size) localStorage.setItem(key, JSON.stringify(Object.fromEntries(current)));
	else localStorage.removeItem(key);
}

// A reconnect snapshot can predate a completed save, including a deletion.
export function mergeTags(local: Map<string, string[]>, stored: Record<string, string[]>, edits: ReadonlyMap<string, string[]>) {
	const result = new Map(local);
	for (const [id, tags] of Object.entries(stored)) {
		const previous = local.get(id);
		result.set(id, previous ? parseTags([...tags, ...previous].join(',')) : tags);
	}
	for (const [id, tags] of edits) {
		if (tags.length) result.set(id, tags);
		else result.delete(id);
	}
	return result;
}

export function isFavoriteSearch(term: string) {
	const text = term.trim();
	return text.startsWith('#') ? !!text.slice(1).trim() : text.length >= 3;
}
