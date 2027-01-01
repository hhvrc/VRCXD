import type { FeedEntry } from '#lib/api/types.js';
import { newestFirst } from '#lib/live/topics/feed.js';

// The Feed page's rows from its two sources: the table as read over REST (when the page opened, its
// filters changed, or the live connection came back), and the feed topic's rows, which the server
// keeps current. The topic carries the newest rows of every type unfiltered, so they are filtered
// here as GET feed filters them (FeedService.QueryAsync), search and date range and vip included:
// the owner wants those views to stay live. Older rows are only on REST.

export type FeedQuery = {
	/** The types picked; none means every type. */
	types: readonly string[];
	/** Only rows of favorite friends. */
	vip: boolean;
	search: string;
	/** ISO instants, inclusive; empty for no bound. */
	from: string;
	to: string;
	/** User ids left out of every type. */
	excluded: ReadonlySet<string>;
};

const has = (value: string | null | undefined, needle: string) => !!value && value.toLowerCase().includes(needle);

/**
 * Whether GET feed would list the row for this search, as FeedService does per source: a presence
 * row matches the name, its world and its group; a Status row the name, status and description; a
 * Bio row the name, the new bio and the links (not the previous bio); an Avatar row the name and the
 * avatar's name, where the words "private" and "public" instead keep own or other people's avatars
 * (as the original). A search that starts `wrld_` or `grp_` looks at the locations of the presence
 * rows only.
 *
 * One difference from REST: for an Offline row REST matches the world of the event's own instance,
 * while the row carries the world of the location it was left (its previous one). The row is what
 * is here, so the row is what is matched.
 */
export function feedRowMatchesSearch(row: FeedEntry, search: string): boolean {
	const needle = search.trim().toLowerCase();
	if (!needle) return true;
	const presence = row.type === 'GPS' || row.type === 'Online' || row.type === 'Offline';
	if (needle.startsWith('wrld_') || needle.startsWith('grp_')) {
		return presence && (has(row.location, needle) || has(row.previousLocation, needle));
	}
	const name = has(row.displayName, needle);
	switch (row.type) {
		case 'Status':
			return name || has(row.status, needle) || has(row.statusDescription, needle);
		case 'Bio':
			return name || has(row.bio, needle) || has((row.bioLinks ?? []).join('\n'), needle);
		case 'Avatar': {
			const own = row.ownerId === row.userId;
			if (needle.includes('private')) return own || name || has(row.avatarName, needle);
			if (needle.includes('public')) return !own || name || has(row.avatarName, needle);
			return name || has(row.avatarName, needle);
		}
		default:
			return name || has(row.worldName, needle) || has(row.groupName, needle);
	}
}

/** Whether GET feed would list the row for this query. */
export function feedRowMatches(row: FeedEntry, query: FeedQuery): boolean {
	if (query.types.length > 0 && !query.types.includes(row.type)) return false;
	if (query.excluded.has(row.userId)) return false;
	if (query.vip && !row.isFavorite) return false;
	const at = Date.parse(row.createdAt) || 0;
	if (query.from && at < Date.parse(query.from)) return false;
	if (query.to && at > Date.parse(query.to)) return false;
	return feedRowMatchesSearch(row, query.search);
}

const ts = (row: FeedEntry) => Date.parse(row.createdAt) || 0;

/**
 * The table, newest first, at most `max`: the topic's rows that the query shows laid over what REST
 * returned. For the time the topic covers its rows are the truth: its row replaces REST's, and a
 * REST row from that time the topic does not have was hidden since (or no longer matches), and is
 * dropped. What is at or before the topic's oldest row stays as REST read it.
 */
export function mergeFeed(live: readonly FeedEntry[], rest: readonly FeedEntry[], query: FeedQuery, max: number): FeedEntry[] {
	if (live.length === 0) return rest.slice(0, max);
	const keys = new Set(live.map((r) => r.key));
	// At the floor itself a row may be one the topic's cap cut off beside its oldest, so it is kept.
	const floor = Math.min(...live.map(ts));
	const shown = live.filter((r) => feedRowMatches(r, query));
	const older = rest.filter((r) => !keys.has(r.key) && ts(r) <= floor);
	return [...shown, ...older].sort(newestFirst).slice(0, max);
}
