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
	#updates = new Map<string, GameLogRow>();
	#removed = new Set<string>();

	reset() {
		this.#view = undefined;
		this.#cursor = null;
		this.#pending = false;
		this.#updates.clear();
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
		if (this.loading) for (const key of keys) {
			this.#updates.delete(key);
			this.#removed.add(key);
		}
		this.rows = dropSessionRows(this.rows, keys);
	}

	/** Apply the same four kinds the sessions endpoint reads. A page that
	 * started before a delta must not replace newer data when it finishes. */
	upsert(rows: GameLogRow[], snapshot?: GameLogRow[]) {
		const view = this.#view;
		if (!view || view.search.trim() || view.from || view.to) return;
		const relevant = rows.filter((r) => ['Location', 'OnPlayerJoined', 'OnPlayerLeft', 'VideoPlay'].includes(r.type));
		if (!relevant.length) return;
		// A join can arrive before the stay it belongs to. Pick up those
		// events from the topic once the location arrives.
		if (snapshot) {
			const places = new Set(relevant.filter((row) => row.type === 'Location').map((row) => row.location));
			if (places.size) {
				for (const row of snapshot) {
					if (places.has(row.location) && ['OnPlayerJoined', 'OnPlayerLeft', 'VideoPlay'].includes(row.type)) relevant.push(row);
				}
			}
		}
		if (this.loading) {
			for (const row of relevant) {
				this.#removed.delete(row.key);
				this.#updates.set(row.key, row);
			}
			return;
		}
		const locations = new Map(this.rows.locations.map((r) => [r.key, r]));
		const oldest = this.rows.locations.at(-1);
		for (const row of relevant) {
			if (row.type !== 'Location') continue;
			if (this.hasMore && oldest && !locations.has(row.key) && Date.parse(row.createdAt) < Date.parse(oldest.createdAt)) continue;
			locations.set(row.key, row);
		}
		const places = new Set([...locations.values()].map((r) => r.location));
		const events = new Map(this.rows.events.map((r) => [r.key, r]));
		const since = oldest && this.hasMore ? Date.parse(oldest.createdAt) - 1000 : -Infinity;
		for (const row of relevant) {
			if (row.type !== 'Location' && places.has(row.location) && Date.parse(row.createdAt) >= since) events.set(row.key, row);
		}
		this.rows = {
			locations: [...locations.values()].sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt) || (b.id ?? 0) - (a.id ?? 0)),
			events: [...events.values()]
		};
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
		if (this.#updates.size) {
			this.upsert([...this.#updates.values()]);
			this.#updates.clear();
		}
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
