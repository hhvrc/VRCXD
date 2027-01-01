import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
import { forgetPlayerModerations } from '#lib/people/player-moderations.js';
import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

export type LogType = { value: string; readonly label: string };

// The state the original's log tables (Friend Log, Moderation) share: rows from one account
// source, a type filter kept under the original's storage name, and a search box. Each page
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
	readonly #matches: (row: Row, term: string) => boolean;

	/** `matches` says whether a row stays for the trimmed, lowercased search term (empty when none). */
	constructor(options: LogType[], filtersKey: string, matches: (row: Row, term: string) => boolean) {
		this.options = options;
		this.#filtersKey = filtersKey;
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
}

export class ModerationTable<Row extends { type: string }> extends LogTable<Row> {
	#account?: string;
	#request = 0;

	// The server mirrors successful deletes immediately. Only explicit refresh asks VRChat.
	change = async (account: string, removePath?: string) => {
		if (!account || account !== vrchatAuth.ownerUserId) return;
		const request = ++this.#request;
		this.confirming = undefined;
		this.loading = true;
		try {
			if (removePath) await api.delete(accountPath(account, `/moderations/${removePath}`));
			else await api.post(accountPath(account, '/moderations/refresh'));
			forgetPlayerModerations(account);
		} catch (err) {
			if (account === vrchatAuth.ownerUserId && request === this.#request) this.error = ApiError.from(err).message;
		} finally {
			if (account === vrchatAuth.ownerUserId && request === this.#request) this.loading = false;
		}
	};

	load = async () => {
		const account = vrchatAuth.ownerUserId;
		if (account !== this.#account) {
			this.rows = [];
			this.confirming = undefined;
			this.error = '';
			this.#account = account;
			this.loading = false;
			this.#request++;
		}
		if (!account) return;
		const request = ++this.#request;
		const current = () => request === this.#request && account === vrchatAuth.ownerUserId;
		this.loading = true;
		try {
			const rows = await api.get<Row[]>(accountPath(account, '/moderations'));
			if (!current()) return;
			this.rows = rows;
			this.error = '';
		} catch (err) {
			if (current()) this.error = ApiError.from(err).message;
		} finally {
			if (current()) this.loading = false;
		}
	};
}
