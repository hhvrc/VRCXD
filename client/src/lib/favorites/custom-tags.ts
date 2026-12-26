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

export function saveTags(key: string, id: string, input: string) {
	// Read again so changes to other favorites in another tab survive.
	const current = readTags(key);
	const tags = parseTags(input);
	if (tags.length) current.set(id, tags);
	else current.delete(id);
	if (current.size) localStorage.setItem(key, JSON.stringify(Object.fromEntries(current)));
	else localStorage.removeItem(key);
	return current;
}

export function isFavoriteSearch(term: string) {
	const text = term.trim();
	return text.startsWith('#') ? !!text.slice(1).trim() : text.length >= 3;
}
