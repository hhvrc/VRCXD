import type { GameLogRow } from './game-log-sessions.js';

export type SessionsPage = { locations: GameLogRow[]; events: GameLogRow[]; hasMore: boolean };
export type LoadedSessions = { locations: GameLogRow[]; events: GameLogRow[] };

const newestFirst = (a: GameLogRow, b: GameLogRow) => b.createdAt.localeCompare(a.createdAt) || (b.id ?? 0) - (a.id ?? 0);

/**
 * The newest page merged over what is loaded, so the pages already scrolled in stay. The page is
 * the truth for what it covers (the stays as old as its oldest one, and the events of its places
 * since a second before that): a loaded row in that range the page no longer has was deleted, so it
 * leaves the open view. The original removes a deleted entry from its list at once.
 */
export function mergeNewestSessions(loaded: LoadedSessions, page: SessionsPage): LoadedSessions {
	const keep = <T extends { key: string }>(fresh: T[], old: T[], stale: (row: T) => boolean) => {
		const keys = new Set(fresh.map((row) => row.key));
		return [...fresh, ...old.filter((row) => !keys.has(row.key) && !stale(row))];
	};
	const oldest = page.hasMore && page.locations.length > 0 ? [...page.locations].sort(newestFirst).at(-1)! : null;
	const places = new Set(page.locations.map((row) => row.location));
	const eventSince = oldest ? Date.parse(oldest.createdAt) - 1000 : Number.NEGATIVE_INFINITY;
	const locations = keep(page.locations, loaded.locations, (row) => !oldest || newestFirst(row, oldest) <= 0).sort(newestFirst);
	// What was recorded in a place no stay is left for would land in another stay by its time.
	const left = new Set(locations.map((row) => row.location));
	const gone = new Set(loaded.locations.filter((row) => !locations.some((kept) => kept.key === row.key)).map((row) => row.location).filter((place) => !left.has(place)));
	const events = keep(page.events, loaded.events, (row) => !!row.location && (gone.has(row.location) || (places.has(row.location) && Date.parse(row.createdAt) >= eventSince)));
	return { locations, events };
}

/**
 * The keys that left the game log topic's rows between two values: removed, not pushed off the end
 * by newer rows (what is older than the oldest row it holds is not known to be gone).
 */
export function removedKeys(before: GameLogRow[], after: GameLogRow[]): string[] {
	if (after.length === 0) return [];
	const kept = new Set(after.map((row) => row.key));
	const oldest = after.reduce((a, b) => (newestFirst(a, b) > 0 ? a : b));
	return before.filter((row) => !kept.has(row.key) && newestFirst(row, oldest) < 0).map((row) => row.key);
}

/** What is loaded without the removed rows, and without what was recorded in a place no stay is left for. */
export function dropSessionRows(loaded: LoadedSessions, keys: string[]): LoadedSessions {
	if (!keys.length) return loaded;
	const gone = new Set(keys);
	const locations = loaded.locations.filter((row) => !gone.has(row.key));
	const left = new Set(locations.map((row) => row.location));
	const empty = new Set(loaded.locations.filter((row) => gone.has(row.key)).map((row) => row.location).filter((place) => !left.has(place)));
	return { locations, events: loaded.events.filter((row) => !gone.has(row.key) && !(row.location && empty.has(row.location))) };
}
