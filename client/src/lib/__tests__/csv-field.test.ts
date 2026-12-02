import { describe, expect, test } from 'vitest';
import { csvField } from '../helpers/csv.js';

// The original's needsCsvQuotes and formatCsvField, as the export dialogs, the favorites export
// and the group member CSV export use them.
describe('csv fields', () => {
	test('plain text and empty strings are not quoted', () => {
		expect(csvField('hello world')).toBe('hello world');
		expect(csvField('')).toBe('');
	});

	test('commas, double quotes and control characters are quoted', () => {
		expect(csvField('a,b')).toBe('"a,b"');
		expect(csvField('line1\nline2')).toBe('"line1\nline2"');
		expect(csvField('tab\there')).toBe('"tab\there"');
	});

	test('double quotes inside are doubled', () => {
		expect(csvField('say "hi"')).toBe('"say ""hi"""');
	});

	test('any value is taken: nothing is empty, numbers are text', () => {
		expect(csvField(null)).toBe('');
		expect(csvField(undefined)).toBe('');
		expect(csvField(42)).toBe('42');
		expect(csvField('hello')).toBe('hello');
		expect(csvField('a,"b"')).toBe('"a,""b"""');
	});
});
