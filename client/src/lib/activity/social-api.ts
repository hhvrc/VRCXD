// The Activity page's requests: the server's social aggregates under /1/accounts/{id}/social.
// There is no live topic for them (they are answers over a period, not a stream), so this small
// module is the one place that asks; the page and its tests go through it.

import { api } from '#lib/api/client.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { periodQuery, type ActivityPeriod, type BestTimeResult, type PeriodSummary } from './social.js';

/** How many rows each list of the page shows. */
export const ACTIVITY_LIST_ROWS = 10;

/** The period in one answer: own playtime and streaks, top worlds, most time with, people often met, fading friends. */
export function fetchPeriodSummary(period: ActivityPeriod, at: Date = new Date()): Promise<PeriodSummary> {
	return api.get<PeriodSummary>(ownPath('/social/summary'), { ...periodQuery(period, at), limit: ACTIVITY_LIST_ROWS });
}

/** How many friends were online in each hour of the week, in this browser's time zone. */
export function fetchBestTime(period: ActivityPeriod, at: Date = new Date()): Promise<BestTimeResult> {
	return api.get<BestTimeResult>(ownPath('/social/best-time'), periodQuery(period, at));
}
