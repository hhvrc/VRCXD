import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import { newestFirst } from '#lib/live/topics/game-log.js';

// The Game Log page's rows from its two sources: the table as read over REST (when the page opened,
// its filters or search changed, or the live connection came back), and the game_log topic's rows,
// which the server keeps current. The topic carries the newest rows of every type unfiltered, so
// they are filtered here as GET game-log filters them (GameLogQueries.ListAsync).

export type GameLogQuery = {
	/** The types picked; none means every type. */
	types: readonly string[];
	/** Only rows of favorite friends, and the rows that name no user. */
	vip: boolean;
	search: string;
};

/** The rows GET game-log keeps with vip: the kinds with no user, and favorites'. */
const NO_USER = new Set(['Location', 'Event', 'StringLoad', 'ImageLoad']);

/** Whether GET game-log would list the row for this query, leaving the search aside. */
export function gameLogRowMatches(row: GameLogRow, query: GameLogQuery): boolean {
	if (query.types.length > 0 && !query.types.includes(row.type)) return false;
	return !query.vip || NO_USER.has(row.type) || row.isFavorite;
}

const ts = (row: GameLogRow) => Date.parse(row.createdAt) || 0;

/**
 * The table, newest first, at most `max`: the topic's rows that the query shows laid over what REST
 * returned. For the time the topic covers its rows are the truth: its row replaces REST's, and a
 * REST row from that time the topic does not have was hidden since, and is dropped. What is at or
 * before the topic's oldest row stays as REST read it. A search is the server's (it matches text
 * the rows do not all carry), so while one is typed the table is what REST found.
 */
export function mergeGameLog(live: readonly GameLogRow[], rest: readonly GameLogRow[], query: GameLogQuery, max: number): GameLogRow[] {
	if (live.length === 0 || query.search.trim()) return rest.slice(0, max);
	const keys = new Set(live.map((r) => r.key));
	// At the floor itself a row may be one the topic's cap cut off beside its oldest, so it is kept.
	const floor = Math.min(...live.map(ts));
	const shown = live.filter((r) => gameLogRowMatches(r, query));
	const older = rest.filter((r) => !keys.has(r.key) && ts(r) <= floor);
	return [...shown, ...older].sort(newestFirst).slice(0, max);
}
