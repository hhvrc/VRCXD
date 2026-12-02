/** The original's formatCsvField: nothing is an empty field, and a comma, a double quote or a control character quotes it. */
export function csvField(value: unknown): string {
	if (value === null || value === undefined) return '';
	const text = String(value);
	// eslint-disable-next-line no-control-regex
	return /[\x00-\x1f,"]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}
