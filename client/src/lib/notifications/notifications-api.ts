import { accountPath, api, type PagedResult } from '#lib/api/client.js';
import type { Notification } from '#lib/api/types.js';

// The notifications list as REST serves it, in one place so pages and components do not ask for
// it themselves (architecture.test.ts). The account's newest notifications are not read here:
// they come from the notifications topic through notificationCenter. What is left for REST is
// the log behind them, which the topic does not carry.

/** The server's page size limit for the list. */
const PAGE_SIZE = 500;

/** The account's notification log, hidden rows included, newest first, at most `max` rows: the Notifications page's table. */
export async function loadNotificationLog(account: string, max: number): Promise<Notification[]> {
	const all: Notification[] = [];
	for (let pageNumber = 1; all.length < max; pageNumber++) {
		const page = await api.get<PagedResult<Notification>>(accountPath(account, '/notifications'), { page: pageNumber, pageSize: PAGE_SIZE, includeHidden: true });
		all.push(...page.items);
		if (pageNumber >= page.totalPages || page.items.length === 0) break;
	}
	return all.slice(0, max);
}
