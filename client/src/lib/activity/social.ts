// The Activity page's view model: the shapes of the server's social aggregates
// (server/Common/Features/Activity/ActivityResults.cs) and what the page works out from them
// before drawing. Nothing here fetches or holds state; social-api.ts does the fetching.

export type TimeWindow = { from: string; to: string; utcOffsetMinutes: number; label: string };

export type CoPresenceRow = {
	userId: string;
	displayName: string;
	isFriend: boolean;
	timeMs: number;
	sharedDays: number;
	encounters: number;
	lastSeenTogether: string;
};

export type CoPresenceResult = { window: TimeWindow; audience: string; orderedBy: string; total: number; rows: CoPresenceRow[]; summary: string; caveats: string[] };

export type FadingFriendRow = { userId: string; displayName: string; timeMs: number; previousTimeMs: number; dropMs: number; lastSeenTogether: string };

export type FadingFriendsResult = { window: TimeWindow; previousWindow: TimeWindow; total: number; rows: FadingFriendRow[]; summary: string; caveats: string[] };

export type ActivityBucket = { key: string; timeMs: number };

export type ActivityTotals = { playtimeMs: number; sessions: number; visits: number; instances: number; worlds: number; activeDays: number };

export type ActivityStreaks = {
	activeDays: number;
	longestStreak: number;
	longestStreakStart: string | null;
	longestStreakEnd: string | null;
	longestBreak: number;
	currentStreak: number;
	firstActiveDay: string | null;
	lastActiveDay: string | null;
};

export type ActivityWorldRow = { worldId: string; worldName: string; thumbnailImageUrl?: string | null; timeMs: number; visits: number; lastVisited: string };

export type OwnActivityResult = {
	window: TimeWindow;
	totals: ActivityTotals;
	streaks: ActivityStreaks;
	topWorlds: ActivityWorldRow[];
	byWeekday: ActivityBucket[];
	byHour: ActivityBucket[];
	summary: string;
	caveats: string[];
};

export type PeriodSummary = {
	window: TimeWindow;
	own: OwnActivityResult;
	mostTimeWith: CoPresenceResult;
	nonFriendsOftenSeen: CoPresenceResult;
	fadingFriends: FadingFriendsResult;
	summary: string;
	caveats: string[];
};

/** One hour of the week: weekday is ISO 8601's, 1 for Monday to 7 for Sunday. */
export type HourOfWeekRow = { weekday: number; hour: number; averageFriends: number; mostFriends: number; timesAllOnline: number; occurrences: number };

export type BestTimeResult = { window: TimeWindow; rows: HourOfWeekRow[]; best: HourOfWeekRow[]; summary: string; caveats: string[] };

/** The periods the page offers, as the server's time window names. */
export const ACTIVITY_PERIODS = ['7d', '30d', '90d', '1y', 'all'] as const;
export type ActivityPeriod = (typeof ACTIVITY_PERIODS)[number];

export function isActivityPeriod(value: string): value is ActivityPeriod {
	return (ACTIVITY_PERIODS as readonly string[]).includes(value);
}

/**
 * The browser's offset from UTC in minutes, east of Greenwich positive: what the server takes as
 * utcOffsetMinutes. JavaScript counts the other way round (minutes to add to local time to get UTC).
 */
export function utcOffsetMinutes(at: Date = new Date()): number {
	const offset = -at.getTimezoneOffset();
	return offset === 0 ? 0 : offset;
}

/** The query every aggregate takes for a period of the page. */
export function periodQuery(period: ActivityPeriod, at: Date = new Date()): { window: string; utcOffsetMinutes: number } {
	return { window: period, utcOffsetMinutes: utcOffsetMinutes(at) };
}

/** A bar's width in percent of the longest one, never so thin it cannot be seen. */
export function barPercent(value: number, max: number, floor = 4): number {
	if (!(max > 0) || !(value > 0)) return floor;
	return Math.min(100, Math.max(floor, (value / max) * 100));
}

export type Ranked<T> = T & { rank: number; percent: number };

/** Rows in the order given, numbered, each with its bar against the largest value among them. */
export function ranked<T>(rows: readonly T[], value: (row: T) => number): Ranked<T>[] {
	const max = rows.reduce((most, row) => Math.max(most, value(row)), 0);
	return rows.map((row, index) => ({ ...row, rank: index + 1, percent: barPercent(value(row), max) }));
}

/** How much less time, in whole percent of the time before: 100 when there was none at all this time. */
export function dropPercent(row: Pick<FadingFriendRow, 'timeMs' | 'previousTimeMs'>): number {
	if (!(row.previousTimeMs > 0)) return 0;
	return Math.round(Math.min(1, Math.max(0, 1 - row.timeMs / row.previousTimeMs)) * 100);
}

/** Whether the game log gave the period anything to show. */
export function hasPlaytime(summary: PeriodSummary | null | undefined): boolean {
	return !!summary && (summary.own.totals.visits > 0 || summary.mostTimeWith.rows.length > 0);
}

export type WeekStart = 0 | 1 | 6;

/**
 * The rows of a week grid, top to bottom, as JavaScript day numbers (0 for Sunday), beginning
 * with the day Settings > Interface > Week Starts On names.
 */
export function weekOrder(weekStartsOn: WeekStart): number[] {
	return Array.from({ length: 7 }, (_, index) => (weekStartsOn + index) % 7);
}

/** Short weekday names for those rows, in the given locale (the browser's when left out). */
export function weekdayLabels(weekStartsOn: WeekStart, locale?: string): string[] {
	const format = new Intl.DateTimeFormat(locale, { weekday: 'short', timeZone: 'UTC' });
	// 2023-01-01 was a Sunday.
	return weekOrder(weekStartsOn).map((day) => format.format(new Date(Date.UTC(2023, 0, 1 + day))));
}

export type HeatGrid = {
	/** [hour, row, level] per cell, level 0 to 1 of the busiest hour: what the heatmap series draws. */
	cells: [number, number, number][];
	/** The server's row behind a cell, for its tooltip. */
	at: (hour: number, row: number) => HourOfWeekRow | undefined;
	/** The highest average in the grid; 0 when nobody was seen online. */
	peak: number;
};

/**
 * The best-time rows as a 7 by 24 grid with the week beginning where the user's setting says.
 * The server numbers weekdays 1 (Monday) to 7 (Sunday); the grid's rows follow weekOrder.
 */
export function heatGrid(rows: readonly HourOfWeekRow[], weekStartsOn: WeekStart): HeatGrid {
	const order = weekOrder(weekStartsOn);
	const rowOf = new Map(order.map((day, row) => [day, row]));
	const byCell = new Map<number, HourOfWeekRow>();
	let peak = 0;
	for (const cell of rows) {
		if (cell.hour < 0 || cell.hour > 23) continue;
		const row = rowOf.get(cell.weekday % 7);
		if (row === undefined) continue;
		byCell.set(row * 24 + cell.hour, cell);
		peak = Math.max(peak, cell.averageFriends);
	}
	const cells: [number, number, number][] = [];
	for (let row = 0; row < 7; row++) {
		for (let hour = 0; hour < 24; hour++) {
			const value = byCell.get(row * 24 + hour)?.averageFriends ?? 0;
			cells.push([hour, row, peak > 0 ? value / peak : 0]);
		}
	}
	return { cells, at: (hour, row) => byCell.get(row * 24 + hour), peak };
}

/** An average of friends with one decimal, and none for a whole number: 3, 3.4. */
export function averageText(value: number): string {
	const rounded = Math.round(value * 10) / 10;
	return Number.isInteger(rounded) ? String(rounded) : rounded.toFixed(1);
}
