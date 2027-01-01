import { describe, expect, test } from 'vitest';
import { LegacyCompare, type CompareTransport, type Comparison, type TableComparison } from '../settings/legacy-compare.svelte.js';

const status: TableComparison = {
	source: 'feed_status',
	target: 'user_status_changes',
	folded: 0,
	fileRows: 10,
	serverRows: 9,
	fileOutsideWindow: 0,
	serverOutsideWindow: 0,
	matched: 6,
	differs: 3,
	onlyInFile: 1,
	onlyOnServer: 0,
	compared: [
		{ name: 'status', filledFromVrchat: false, overwritable: true },
		{ name: 'status_description', filledFromVrchat: false, overwritable: true },
		{ name: 'display_name', filledFromVrchat: true, overwritable: true }
	],
	columns: { status_description: 2, display_name: 1 },
	sampleDiffers: [],
	sampleOnlyInFile: [],
	sampleOnlyOnServer: [],
	notes: []
};
const presence: TableComparison = { ...status, source: 'feed_gps + feed_online_offline', target: 'presence_events', columns: {}, differs: 0 };
const comparison: Comparison = { generatedAt: '2026-12-16T00:00:00Z', comparisons: [status, presence], notes: [] };
const friendships: TableComparison = { ...status, target: 'friendships (started_at)', choosable: false };

function loaded(result: Comparison | null = comparison) {
	const calls: string[] = [];
	const transport: CompareTransport = {
		async compare(uploadId) {
			calls.push(`compare ${uploadId}`);
		},
		async comparison() {
			calls.push('comparison');
			return result ?? undefined;
		}
	};
	return { review: new LegacyCompare(transport), calls };
}

describe('the review of the file against the server', () => {
	test('every table starts at add what is missing, and the import goes out as it always did', async () => {
		const { review } = loaded();
		await review.load();

		expect(Object.values(review.choices).map((c) => c.mode)).toEqual(['add', 'add']);
		expect(review.body).toBeUndefined();
		expect(review.unconfirmed).toEqual([]);
	});

	test('a table the import takes no choice for yet is shown but has none', async () => {
		const { review } = loaded({ ...comparison, comparisons: [status, friendships] });
		await review.load();

		expect(Object.keys(review.choices)).toEqual(['user_status_changes']);
	});

	test('a skipped table is named in the body', async () => {
		const { review } = loaded();
		await review.load();

		review.setMode('presence_events', 'skip');

		expect(review.body).toEqual({ skipTables: ['presence_events'], overwrite: {} });
	});

	test('an overwrite is not sent until a column is picked and the table name is typed whole', async () => {
		const { review } = loaded();
		await review.load();
		review.setMode('user_status_changes', 'overwrite');

		expect(review.unconfirmed).toEqual(['user_status_changes']);
		expect(review.body).toBeUndefined();

		review.toggleColumn('user_status_changes', 'status_description');
		review.type('user_status_changes', 'user_status');
		expect(review.confirmed('user_status_changes')).toBe(false);

		review.type('user_status_changes', 'user_status_changes');
		expect(review.confirmed('user_status_changes')).toBe(true);
		expect(review.unconfirmed).toEqual([]);
		expect(review.body).toEqual({ skipTables: [], overwrite: { user_status_changes: { columns: ['status_description'], confirm: 'user_status_changes' } } });
	});

	test('the name must match exactly, not by case or by spaces', async () => {
		const { review } = loaded();
		await review.load();
		review.setMode('user_status_changes', 'overwrite');
		review.toggleColumn('user_status_changes', 'status');

		for (const typed of ['USER_STATUS_CHANGES', ' user_status_changes', 'user_status_changes ']) {
			review.type('user_status_changes', typed);
			expect(review.confirmed('user_status_changes')).toBe(false);
		}
	});

	test('leaving overwrite forgets the columns and the typed name, so switching it on again starts from nothing', async () => {
		const { review } = loaded();
		await review.load();
		review.setMode('user_status_changes', 'overwrite');
		review.toggleColumn('user_status_changes', 'status');
		review.type('user_status_changes', 'user_status_changes');

		review.setMode('user_status_changes', 'add');
		review.setMode('user_status_changes', 'overwrite');

		expect(review.choices.user_status_changes).toEqual({ mode: 'overwrite', columns: [], typed: '' });
		expect(review.body).toBeUndefined();
	});

	test('a column can be picked only while the table is set to overwrite', async () => {
		const { review } = loaded();
		await review.load();

		review.toggleColumn('user_status_changes', 'status');

		expect(review.choices.user_status_changes.columns).toEqual([]);
	});

	test('the warning counts the values the picked columns would replace', async () => {
		const { review } = loaded();
		await review.load();
		review.setMode('user_status_changes', 'overwrite');
		review.toggleColumn('user_status_changes', 'status_description');
		review.toggleColumn('user_status_changes', 'display_name');

		expect(review.replacing(status)).toBe(3);
		expect(review.replacing(presence)).toBe(0);
	});

	test('a check with no comparison leaves nothing to review, and starting a comparison forgets the last', async () => {
		const { review, calls } = loaded(null);
		await review.load();
		expect(review.comparison).toBeUndefined();

		await review.start('up_1');

		expect(calls).toEqual(['comparison', 'compare up_1']);
		expect(review.choices).toEqual({});
	});

	test('only the text columns both sides hold are offered for overwriting', () => {
		const { review } = loaded();
		const odd: TableComparison = { ...status, compared: [...status.compared, { name: 'duration', toleranceMs: 5000, filledFromVrchat: false, overwritable: false }] };

		expect(review.overwritable(odd).map((c) => c.name)).toEqual(['status', 'status_description', 'display_name']);
	});
});
