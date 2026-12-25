/** The original's formatCsvField: nothing is an empty field, and a comma, a double quote or a control character quotes it. */
export function csvField(value: unknown): string {
	if (value === null || value === undefined) return '';
	const text = String(value);
	// eslint-disable-next-line no-control-regex
	return /[\x00-\x1f,"]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

/** Preserve the dialog's column order even when columns were reselected in a different order. */
export function selectedCsv<T>(rows: T[], options: { label: string }[], checked: string[], value: (row: T, key: string) => string): string {
	const keys = options.filter((o) => checked.includes(o.label)).map((o) => o.label);
	return keys.join(',') + '\n' + rows.map((row) => keys.map((key) => csvField(value(row, key))).join(',')).join('\n');
}
