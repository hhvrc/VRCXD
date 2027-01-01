import { api, ApiError, getServerToken } from '#lib/api/client.js';

// The review of an original VRCX database against this server, before an import: for each friend
// feed table how many rows match, differ or are on one side only, and what to do about it. Nothing
// is written until the import is asked for, and an overwrite of what the server holds needs the
// table's name typed. The server decides what is safe (it answers 400 LegacyImport.InvalidChoice);
// this module keeps the owner from sending what it would refuse, and says why.

export type ComparedColumn = { name: string; toleranceMs?: number | null; filledFromVrchat: boolean; overwritable: boolean };

export type ComparedRow = {
	userId: string;
	at: string;
	group: string;
	file: Record<string, string | null>;
	server: Record<string, string | null>;
	differing: string[];
};

export type TableComparison = {
	source: string;
	target: string;
	windowless?: boolean;
	windowFrom?: string | null;
	windowTo?: string | null;
	folded: number;
	fileRows: number;
	serverRows: number;
	fileOutsideWindow: number;
	serverOutsideWindow: number;
	matched: number;
	differs: number;
	onlyInFile: number;
	/** Of the rows only in the file: while the server was off, while it was running, and before it recorded when it ran. */
	onlyInFileWhileDown?: number;
	onlyInFileWhileUp?: number;
	onlyInFileBeforeRecords?: number;
	onlyOnServer: number;
	clockOffsetMs?: number | null;
	/** Whether the import takes a choice for this table yet; the others are only shown. */
	choosable?: boolean;
	compared: ComparedColumn[];
	columns: Record<string, number>;
	sampleDiffers: ComparedRow[];
	sampleOnlyInFile: ComparedRow[];
	sampleOnlyOnServer: ComparedRow[];
	notes: string[];
};

export type Comparison = { generatedAt: string; comparisons: TableComparison[]; liveComparisons?: TableComparison[]; notes: string[] };

/** What to do with one table. `add` is the default and today's import: add what is missing and leave the rest. */
export type TableMode = 'add' | 'skip' | 'overwrite';

export type TableChoice = { mode: TableMode; columns: string[]; typed: string };

/** The body of the import request: only what the owner chose, so no choice is the old request. */
export type ImportChoices = { skipTables: string[]; overwrite: Record<string, { columns: string[]; confirm: string }> };

export type CompareTransport = {
	compare(uploadId: string): Promise<unknown>;
	comparison(): Promise<Comparison | undefined>;
};

export const compareApi: CompareTransport = {
	compare: (uploadId) => api.post(`/1/legacy-import/${encodeURIComponent(uploadId)}/compare`),
	comparison: async () => {
		try {
			return await api.get<Comparison>('/1/legacy-import/comparison');
		} catch (err) {
			// None was made since the upload: a plain check has nothing to review.
			if (ApiError.from(err).status === 404) return undefined;
			throw err;
		}
	}
};

/** Hands the report to the browser as a file; the request carries the token, which a plain link cannot. */
export async function downloadReport(kind: 'json' | 'md'): Promise<void> {
	const headers: Record<string, string> = {};
	const token = getServerToken();
	if (token) headers['VrcxToken'] = token;
	const response = await fetch(kind === 'json' ? '/1/legacy-import/comparison' : '/1/legacy-import/comparison.md', { headers });
	if (!response.ok) throw new ApiError(response.status, undefined, `${response.status} ${response.statusText}`);
	const url = URL.createObjectURL(await response.blob());
	const link = document.createElement('a');
	link.href = url;
	link.download = kind === 'json' ? 'vrcx-compare.json' : 'vrcx-compare.md';
	link.click();
	URL.revokeObjectURL(url);
}

export class LegacyCompare {
	comparison = $state<Comparison | undefined>();
	choices = $state<Record<string, TableChoice>>({});
	loading = $state(false);
	error = $state('');

	constructor(private readonly transport: CompareTransport = compareApi) {}

	/** Asks the server for the comparison made on the current file, and starts every table at "add what is missing". */
	async load(): Promise<void> {
		this.loading = true;
		this.error = '';
		try {
			const comparison = await this.transport.comparison();
			this.comparison = comparison;
			this.choices = Object.fromEntries((comparison?.comparisons ?? []).filter((c) => c.choosable !== false).map((c) => [c.target, { mode: 'add' as TableMode, columns: [], typed: '' }]));
		} catch (err) {
			this.error = ApiError.from(err).message;
		} finally {
			this.loading = false;
		}
	}

	forget(): void {
		this.comparison = undefined;
		this.choices = {};
		this.error = '';
	}

	start(uploadId: string): Promise<unknown> {
		this.forget();
		return this.transport.compare(uploadId);
	}

	/** The columns of a table the owner may overwrite: text columns both sides hold. */
	overwritable(table: TableComparison): ComparedColumn[] {
		return table.compared.filter((c) => c.overwritable);
	}

	setMode(target: string, mode: TableMode): void {
		const choice = this.choices[target];
		if (!choice) return;
		// Leaving overwrite forgets what was typed and picked: switching it on again starts from nothing.
		this.choices[target] = mode === 'overwrite' ? { ...choice, mode } : { mode, columns: [], typed: '' };
	}

	toggleColumn(target: string, column: string): void {
		const choice = this.choices[target];
		if (!choice || choice.mode !== 'overwrite') return;
		this.choices[target] = { ...choice, columns: choice.columns.includes(column) ? choice.columns.filter((c) => c !== column) : [...choice.columns, column] };
	}

	type(target: string, typed: string): void {
		const choice = this.choices[target];
		if (choice) this.choices[target] = { ...choice, typed };
	}

	/** An overwrite is ready only with a column picked and the table's own name typed. */
	confirmed(target: string): boolean {
		const choice = this.choices[target];
		return !!choice && choice.mode === 'overwrite' && choice.columns.length > 0 && choice.typed === target;
	}

	/** Tables set to overwrite that are not ready yet: the import waits for them. */
	get unconfirmed(): string[] {
		return Object.entries(this.choices)
			.filter(([target, c]) => c.mode === 'overwrite' && !this.confirmed(target))
			.map(([target]) => target);
	}

	/** Values an import would replace, across the tables set to overwrite: the number the warning names. */
	replacing(table: TableComparison): number {
		const choice = this.choices[table.target];
		if (!choice || choice.mode !== 'overwrite') return 0;
		return choice.columns.reduce((sum, column) => sum + (table.columns[column] ?? 0), 0);
	}

	/** Undefined while no choice was made, so the import goes out exactly as it did before the review existed. */
	get body(): ImportChoices | undefined {
		const skipTables = Object.entries(this.choices).filter(([, c]) => c.mode === 'skip').map(([target]) => target);
		const overwrite: ImportChoices['overwrite'] = {};
		for (const [target, c] of Object.entries(this.choices)) if (this.confirmed(target)) overwrite[target] = { columns: c.columns, confirm: c.typed };
		return skipTables.length === 0 && Object.keys(overwrite).length === 0 ? undefined : { skipTables, overwrite };
	}
}
