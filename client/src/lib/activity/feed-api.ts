import { accountPath, api } from '#lib/api/client.js';
import type { FeedEntry } from '#lib/api/types.js';

// The Feed page's read over REST: the older rows and the filtered and searched views the feed topic
// does not carry. The topic's rows are laid over it (feed-view.ts), so it is read when the filters
// change and when the live connection comes back, not on every row that arrives.

export type FeedRead = {
	types: readonly string[];
	search: string;
	vip: boolean;
	/** ISO instants, empty for no bound. */
	from: string;
	to: string;
	/** Comma separated user ids (excludeParam). */
	exclude: string;
};

export function loadFeed(account: string, read: FeedRead, limit: number): Promise<FeedEntry[]> {
	return api.get<FeedEntry[]>(accountPath(account, '/feed'), {
		types: read.types.join(','),
		search: read.search,
		vip: read.vip,
		from: read.from,
		to: read.to,
		exclude: read.exclude,
		limit
	});
}
