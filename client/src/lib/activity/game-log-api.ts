import { accountPath, api } from '#lib/api/client.js';
import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import type { GameLogQuery } from '#lib/activity/game-log-view.js';

// The Game Log page's read over REST: the history and the filtered and searched views the game_log
// topic does not carry. The topic's rows are laid over it (game-log-view.ts), so it is read when
// the query changes and when the live connection comes back, not on every row that arrives.

export function loadGameLog(account: string, query: GameLogQuery, limit: number): Promise<GameLogRow[]> {
	const term = query.search.trim();
	return api.get<GameLogRow[]>(accountPath(account, '/game-log'), {
		types: query.types.join(','),
		vip: query.vip,
		limit,
		...(term ? { search: term } : {})
	});
}
