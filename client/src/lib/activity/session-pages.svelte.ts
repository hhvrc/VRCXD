import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { GameLogRow } from './game-log-sessions.js';
import { dropSessionRows, mergeNewestSessions, type LoadedSessions, type SessionsPage } from './sessions-merge.js';

const FIRST_BATCH = 10;
const NEXT_BATCH = 5;
const SEARCH_BATCH = 50;
const SEARCH_ATTEMPTS = 3;

type View = { account: string; search: string; from: string; to: string };

// The original's GameLogSessions keeps earlier stays on screen as new ones arrive.
// REST pages can overlap when the player returns to the same instance.
export class SessionPages {
	rows = $state.raw<LoadedSessions>({ locations: [], events: [] });
	hasMore = $state(true);
	loading = $state(false);
	resolved = $state(false);
	error = $state('');
	#cursor: number | null = null;
	#view?: View;
	#pending = false;
	#removed = new Set<string>();

	reset() {
		this.#view = undefined;
		this.#cursor = null;
		this.#pending = false;
		this.#removed.clear();
		this.rows = { locations: [], events: [] };
		this.hasMore = true;
		this.loading = false;
		this.resolved = false;
		this.error = '';
	}

	reload(view: View, count: () => number) {
		this.reset();
		this.#view = { ...view };
		return this.more(count);
	}

	remove(keys: string[]) {
		if (!keys.length) return;
		if (this.loading) for (const key of keys) this.#removed.add(key);
		this.rows = dropSessionRows(this.rows, keys);
	}

	#page(view: View, limit: number, beforeId: number | null) {
		const params: Record<string, string | number> = { limit };
		if (beforeId !== null) params.beforeId = beforeId;
		if (view.from) params.from = view.from;
		if (view.to) params.to = view.to;
		return api.get<SessionsPage>(accountPath(view.account, '/game-log/sessions'), params);
	}

	async more(count: () => number) {
		const view = this.#view;
		if (!view || this.loading || !this.hasMore) return;
		this.loading = true;
		try {
			const searching = !!view.search.trim() && !view.from && !view.to;
			const before = count();
			let attempts = 0;
			do {
				const limit = searching ? SEARCH_BATCH : this.#cursor === null ? FIRST_BATCH : NEXT_BATCH;
				const page = await this.#page(view, limit, this.#cursor);
				if (view !== this.#view) return;
				this.#cursor = page.locations.at(-1)?.id ?? this.#cursor;
				this.hasMore = page.hasMore;
				const events = new Map(this.rows.events.map((row) => [row.key, row]));
				for (const row of page.events) events.set(row.key, row);
				this.rows = dropSessionRows({
					locations: [...this.rows.locations, ...page.locations],
					events: [...events.values()]
				}, [...this.#removed]);
				attempts++;
			} while (searching && this.hasMore && count() === before && attempts < SEARCH_ATTEMPTS);
			this.error = '';
		} catch (err) {
			if (view === this.#view) this.error = ApiError.from(err).message;
		} finally {
			if (view === this.#view) this.#finish();
		}
	}

	#finish() {
		this.#removed.clear();
		this.loading = false;
		this.resolved = true;
		if (this.#pending) {
			this.#pending = false;
			void this.refresh();
		}
	}

	async refresh() {
		const view = this.#view;
		if (!view || view.search.trim() || view.from || view.to) return;
		if (this.loading) {
			this.#pending = true;
			return;
		}
		this.loading = true;
		try {
			const anchor = this.rows.locations[0];
			const locations: GameLogRow[] = [];
			const events = new Map<string, GameLogRow>();
			let before: number | null = null;
			let hasMore: boolean;
			// A reconnect can span more than one page. Cross the old boundary even
			// when the anchor itself was hidden, using the server's time and id order.
			for (;;) {
				const page: SessionsPage = await this.#page(view, FIRST_BATCH, before);
				if (view !== this.#view) return;
				locations.push(...page.locations);
				for (const row of page.events) events.set(row.key, row);
				hasMore = page.hasMore;
				const last = page.locations.at(-1);
				if (!anchor || !hasMore || !last || last.createdAt < anchor.createdAt ||
					(last.createdAt === anchor.createdAt && last.id <= anchor.id)) break;
				if (last.id === before) throw new Error('Game log cursor did not advance');
				before = last.id;
			}
			const merged = mergeNewestSessions(this.rows, { locations, events: [...events.values()], hasMore });
			this.rows = dropSessionRows(merged, [...this.#removed]);
			if (!hasMore || merged.locations.length === locations.length) {
				this.#cursor = merged.locations.at(-1)?.id ?? null;
				this.hasMore = hasMore;
			}
			this.error = '';
		} catch (err) {
			if (view === this.#view) this.error = ApiError.from(err).message;
		} finally {
			if (view === this.#view) this.#finish();
		}
	}
}
