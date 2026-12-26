import { beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import { createRawSnippet, type Component } from 'svelte';

// Upstream issues and PRs about what a table shows: the shared data table, the group moderation
// tables and the Player List, as server renders with the table state saved in the browser.

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/live/topics/current-instance.svelte.js', () => ({
	CurrentInstanceView: class {
		loaded = true;
		waiting = false;
		instance = {
			location: 'wrld_a:1',
			joinedAt: '2026-01-01T00:00:00Z',
			world: { id: 'wrld_a', name: 'Great Pug', description: '', tags: [], platforms: [], releaseStatus: 'public' },
			players: [
				{ userId: 'usr_v', displayName: 'Vera', joinedAt: '2026-01-01T00:00:00Z', platform: 'android', trustLevel: 'Visitor', tags: [], bioLinks: [], sharedGroups: [{ id: 'grp_chess', name: 'Chess' }], ageVerified: true },
				{ userId: 'usr_t', displayName: 'Tess', joinedAt: '2026-01-01T00:05:00Z', platform: 'android', trustLevel: 'Trusted User', tags: ['system_trust_veteran'], bioLinks: [], sharedGroups: [], note: 'Verified adult' }
			]
		};
		follow() {
			return () => {};
		}
	}
}));

const stored = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => stored.get(key) ?? null,
	setItem: (key: string, value: string) => void stored.set(key, value),
	removeItem: (key: string) => void stored.delete(key)
});
vi.stubGlobal('window', { addEventListener: () => {}, removeEventListener: () => {}, matchMedia: () => ({ matches: false, addEventListener: () => {} }) });

const { default: Host } = await import('./fixtures/tooltip-render-host.svelte');
const { default: DataTable } = await import('../components/common/data-table.svelte');
const { default: MemberTable } = await import('../components/group-moderation/member-table.svelte');
const { default: PlayerList } = await import('../../routes/player-list/+page.svelte');
const { writeTableState } = await import('../settings/table-state.js');
const { appearance, TABLE_MAX_SIZE_MAX } = await import('../settings/appearance.svelte.js');

const html = (component: unknown, props: Record<string, unknown>) =>
	render(Host, { props: { component: component as Component<Record<string, unknown>>, props } }).body;
/** The names drawn, in the order they are drawn in. */
const shown = (body: string, names: string[]) =>
	names
		.map((name) => ({ name, at: body.indexOf(`>${name}<`) }))
		.filter(({ at }) => at >= 0)
		.sort((a, b) => a.at - b.at)
		.map(({ name }) => name);

type Row = { name: string; count: number };
const nameCell = createRawSnippet<[Row]>((row) => ({ render: () => `<span>${row().name}</span>` }));
const columns = [{ id: 'count', label: 'Count', sortable: true, value: (row: Row) => row.count, cell: nameCell }];
const table = (rows: Row[], persistKey: string, extra: Record<string, unknown> = {}) => html(DataTable, { rows, columns, persistKey, rowKey: (row: Row) => row.name, ...extra });

beforeEach(() => stored.clear());

// Sorting the friend list by join count or time together ordered only the page being looked at, so
// each page had its own top and bottom.
describe('upstream #1582 #1556 #1567 a sort runs over every page', () => {
	test('the first page holds the largest of all the rows, not of the first ones loaded', () => {
		const rows = [1, 4, 2, 9, 7, 3].map((count) => ({ name: `row ${count}`, count }));
		const body = table(rows, 'sorted', { initialSort: { id: 'count', desc: true }, pageSize: 2 });
		expect(shown(body, rows.map((row) => row.name))).toEqual(['row 9', 'row 7']);
	});
});

// The friend list stopped at 500 people, the Max Table Size meant for the logs.
describe('upstream #1658 the table is not capped', () => {
	test('pages are offered for every one of 1200 rows', () => {
		const rows = Array.from({ length: 1200 }, (_, i) => ({ name: `row ${i}`, count: i }));
		const body = table(rows, 'long', { pageSize: 100 });
		// The pager's last page: 12 pages of 100 hold all of them.
		expect(body).toContain('data-value="12"');
	});
});

// The rows per page chosen under a table and a second setting elsewhere disagreed; the choice made
// at the table is the one that stays.
describe('upstream #1409 the page size picked on a table', () => {
	test('is what the table comes back with', () => {
		const rows = [1, 2, 3, 4].map((count) => ({ name: `row ${count}`, count }));
		writeTableState('picked', { pageSize: 2 });
		const names = rows.map((row) => row.name);
		expect(shown(table(rows, 'picked'), names)).toEqual(['row 1', 'row 2']);
	});
});

// The rows per page and the size of the logs stopped at small fixed numbers.
describe('upstream #1258 larger table limits', () => {
	test('a page size of 1000 and the largest table size can be set, and the table pages by it', () => {
		const sizes = appearance.tablePageSizes.value;
		const max = appearance.maxTableSize.value;
		try {
			appearance.tablePageSizes.value = [10, 1000];
			appearance.maxTableSize.value = TABLE_MAX_SIZE_MAX;
			expect(appearance.tablePageSizes.value).toEqual([10, 1000]);
			expect(appearance.maxTableSize.value).toBe(10000);
			const rows = Array.from({ length: 1200 }, (_, i) => ({ name: `row ${i}`, count: i }));
			writeTableState('large', { pageSize: 1000 });
			const body = table(rows, 'large');
			expect(shown(body, ['row 0', 'row 999', 'row 1000'])).toEqual(['row 0', 'row 999']);
		} finally {
			appearance.tablePageSizes.value = sizes;
			appearance.maxTableSize.value = max;
		}
	});
});

// The sort arrows went back to the default order after visiting another page.
describe('upstream #1436 #1230 the sort picked on a table', () => {
	const rows = [2, 3, 1].map((count) => ({ name: `row ${count}`, count }));
	const names = ['row 1', 'row 2', 'row 3'];
	const drawn = () => shown(table(rows, 'feed', { initialSort: { id: 'count', desc: true } }), names);

	test('wins over the table’s own default when the table is drawn again', () => {
		expect(drawn()).toEqual(['row 3', 'row 2', 'row 1']);
		writeTableState('feed', { sorting: [{ id: 'count', desc: false }] });
		expect(drawn()).toEqual(['row 1', 'row 2', 'row 3']);
	});
});

// Group bans could no longer be sorted by name or by date.
describe('upstream #1637 sorting the group bans', () => {
	const rows = [
		{ userId: 'usr_b', user: { id: 'usr_b', displayName: 'Bea' }, bannedAt: '2026-03-01T00:00:00Z' },
		{ userId: 'usr_a', user: { id: 'usr_a', displayName: 'Ada' }, bannedAt: '2026-01-01T00:00:00Z' },
		{ userId: 'usr_c', user: { id: 'usr_c', displayName: 'Cal' }, bannedAt: '2026-02-01T00:00:00Z' }
	];
	const bans = () => html(MemberTable, { rows, kind: 'bans', persistKey: 'group-moderation:bans' });

	test('by the date banned, newest first, and by name', () => {
		writeTableState('group-moderation:bans', { sorting: [{ id: 'bannedAt', desc: true }] });
		expect(shown(bans(), ['Ada', 'Bea', 'Cal'])).toEqual(['Bea', 'Cal', 'Ada']);
		writeTableState('group-moderation:bans', { sorting: [{ id: 'displayName', desc: false }] });
		expect(shown(bans(), ['Ada', 'Bea', 'Cal'])).toEqual(['Ada', 'Bea', 'Cal']);
	});
});

describe('the Player List', () => {
	// Sorting by Rank went back to the default order after looking at someone's profile.
	test('upstream #1533 #1546 keeps the sort picked when it is drawn again', () => {
		writeTableState('playerList', { sorting: [{ id: 'rank', desc: false }] });
		const ascending = shown(html(PlayerList, {}), ['Vera', 'Tess']);
		writeTableState('playerList', { sorting: [{ id: 'rank', desc: true }] });
		const descending = shown(html(PlayerList, {}), ['Vera', 'Tess']);
		expect(ascending).toHaveLength(2);
		expect(descending).toEqual([...ascending].reverse());
	});

	// Who was age verified could only be found by opening each profile.
	test('upstream #1453 #1157 marks the age verified players, and only them', () => {
		const body = html(PlayerList, {});
		const rows = [...body.matchAll(/<tr [^]*?<\/tr>/g)].map((match) => match[0]);
		const row = (name: string) => rows.find((r) => r.includes(`>${name}<`)) ?? '';
		expect(row('Vera')).toContain('x-tag-age-verification');
		expect(row('Tess')).not.toBe('');
		expect(row('Tess')).not.toContain('x-tag-age-verification');
	});

	// The world's name at the top stopped opening the world.
	test('upstream #1624 names the world as a link to it', () => {
		expect(html(PlayerList, {})).toMatch(/<a [^>]*href="\/world\?id=wrld_a"[^>]*>(?:\s|<!--[^>]*-->)*Great Pug/);
	});

	// The Platform column took a wide part of the table and could not be made narrower.
	test('upstream #1604 has a narrow Platform column with a resize handle', () => {
		const body = html(PlayerList, {});
		const headers = [...body.matchAll(/<th [^]*?<\/th>/g)].map((match) => match[0]);
		const platform = headers.findIndex((header) => />(?:<!--[^>]*-->)*Platform/.test(header));
		expect(platform).toBeGreaterThan(0);
		expect([...body.matchAll(/<col(?: style="([^"]*)")?\s*\/?>/g)][platform][1]).toBe('width: 90px');
		expect(headers[platform]).toContain('cursor-col-resize');
	});

	// Players could not be lined up with the game's own list, which is in name order.
	test('upstream #566 sorts by name, either way', () => {
		writeTableState('playerList', { sorting: [{ id: 'displayName', desc: false }] });
		const ascending = shown(html(PlayerList, {}), ['Vera', 'Tess']);
		writeTableState('playerList', { sorting: [{ id: 'displayName', desc: true }] });
		const descending = shown(html(PlayerList, {}), ['Vera', 'Tess']);
		expect(ascending).toEqual(['Tess', 'Vera']);
		expect(descending).toEqual(['Vera', 'Tess']);
	});

	// Moderators who keep ages in their notes could not see the notes beside the players.
	test('upstream #670 has a Note column with the note of a player that has one', () => {
		const body = html(PlayerList, {});
		const rows = [...body.matchAll(/<tr [^]*?<\/tr>/g)].map((match) => match[0]);
		expect(body).toMatch(/<th [^]*?>(?:<!--[^>]*-->)*Note/);
		expect(rows.find((r) => r.includes('>Tess<'))).toContain('Verified adult');
		expect(rows.find((r) => r.includes('>Vera<'))).not.toContain('Verified adult');
	});
});
