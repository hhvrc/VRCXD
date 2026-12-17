import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

export type LogType = { value: string; readonly label: string };

// The state the original's log tables (Friend Log, Moderation) share: rows from one account
// endpoint, a type filter kept under the original's storage name, and a search box. Each page
// keeps its own columns and how a row matches the search.
export class LogTable<Row extends { type: string }> {
	rows = $state<Row[]>([]);
	loading = $state(false);
	error = $state('');
	types = $state<string[]>([]);
	search = $state('');
	confirming = $state<Confirming | undefined>();

	readonly shown = $derived.by(() => {
		const wanted = new Set(this.types.map((t) => t.toLowerCase()));
		const term = this.search.trim().toLowerCase();
		return this.rows.filter((row) => (wanted.size === 0 || wanted.has(row.type.toLowerCase())) && this.#matches(row, term));
	});

	readonly options: LogType[];
	readonly #filtersKey: string;
	readonly #path: string;
	readonly #matches: (row: Row, term: string) => boolean;

	/** `matches` says whether a row stays for the trimmed, lowercased search term (empty when none). */
	constructor(options: LogType[], filtersKey: string, path: string, matches: (row: Row, term: string) => boolean) {
		this.options = options;
		this.#filtersKey = filtersKey;
		this.#path = path;
		this.#matches = matches;
		this.types = readSetting<string[]>(filtersKey, []);
	}

	typeLabel(type: string) {
		return this.options.find((t) => t.value === type)?.label ?? type;
	}

	setTypes = (value: string[]) => {
		this.types = value;
		storeSetting(this.#filtersKey, value);
	};

	#account?: string;
	#session = 0;
	#request = 0;
	#hiding = 0;
	#dirty = false;
	#hideError = '';

	reset() {
		this.#session++;
		this.#request++;
		this.#account = undefined;
		this.#hiding = 0;
		this.#dirty = false;
		this.#hideError = '';
		this.rows = [];
		this.confirming = undefined;
		this.error = '';
		this.loading = false;
	}

	// A read begun before the DELETE commits can still contain the hidden row.
	// Replay one interrupted read when the last hide finishes.
	async hide(matches: (row: Row) => boolean, remove: () => Promise<unknown>) {
		const session = this.#session;
		const account = this.#account;
		if (!account || account !== vrchatAuth.ownerUserId) return;
		this.#request++;
		this.#dirty ||= this.loading;
		this.loading = false;
		this.rows = this.rows.filter((row) => !matches(row));
		this.confirming = undefined;
		this.#hiding++;
		try {
			await remove();
		} catch (err) {
			if (session !== this.#session) return;
			this.#hideError = ApiError.from(err).message;
			this.#dirty = true;
		} finally {
			if (session === this.#session && --this.#hiding === 0 && this.#dirty) await this.load();
		}
	}

	load = async () => {
		const account = vrchatAuth.ownerUserId;
		if (account !== this.#account) {
			this.reset();
			this.#account = account;
		}
		if (!account) return;
		if (this.#hiding) {
			this.#dirty = true;
			return;
		}
		this.#dirty = false;
		const request = ++this.#request;
		const current = () => request === this.#request && account === vrchatAuth.ownerUserId;
		this.loading = true;
		try {
			const rows = await api.get<Row[]>(accountPath(account, this.#path));
			if (!current()) return;
			this.rows = rows;
			this.error = this.#hideError;
			this.#hideError = '';
		} catch (err) {
			if (current()) this.error = ApiError.from(err).message;
		} finally {
			if (current()) this.loading = false;
		}
	};
}
