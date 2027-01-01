import { beforeEach, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';
import type { Column } from '../components/common/data-table.svelte';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

// Capture the table configuration the page actually passes, before any API calls run.
type Friend = { friendNumber: number; lastActivity?: string; lastLogin?: string; joinCount?: number; timeTogetherMs?: number };
type Props = { persistKey: string; columns: Column<Friend>[] };
const table = vi.hoisted(() => vi.fn<(_renderer: unknown, props: Props) => void>());
vi.mock('#lib/components/common/data-table.svelte', () => ({ default: table }));
const stored = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => stored.get(key) ?? null,
	setItem: (key: string, value: string) => void stored.set(key, value),
	removeItem: (key: string) => void stored.delete(key)
});
vi.stubGlobal('window', { addEventListener: () => {}, removeEventListener: () => {}, matchMedia: () => ({ matches: false, addEventListener: () => {} }) });

const { default: FriendList } = await import('../../routes/friend-list/+page.svelte');
const { default: Moderation } = await import('../../routes/moderation/+page.svelte');
const { default: Notifications } = await import('../../routes/notification/+page.svelte');
const { readTableState, writeTableState } = await import('../settings/table-state.js');

function config(page: Component) {
	table.mockClear();
	void render(page).body;
	expect(table).toHaveBeenCalledOnce();
	return table.mock.calls[0][1];
}

beforeEach(() => stored.clear());

function expectSort(id: string, first: Friend, second: Friend) {
	const column = config(FriendList).columns.find((c) => c.id === id)!;
	expect(column.sortable).toBe(true);
	expect(column.compare!(first, second)).toBeLessThan(0);
	expect(column.compare!(second, first)).toBeGreaterThan(0);
}

// Friends should be sortable by the order they were added.
test('upstream #38 Friend List sorts friend numbers numerically', () => {
	expectSort('friendNumber', { friendNumber: 2 }, { friendNumber: 10 });
});

// Last login and last activity can disagree.
test('upstream #73 #147 Friend List sorts by last login separately from activity', () => {
	expectSort('lastLogin',
		{ friendNumber: 2, lastLogin: '2026-01-01T00:00:00Z', lastActivity: '2026-03-01T00:00:00Z' },
		{ friendNumber: 1, lastLogin: '2026-02-01T00:00:00Z', lastActivity: '2026-02-01T00:00:00Z' });
});

// A frequent visitor can have spent very little time together.
test('upstream #276 #501 join count and time together sort independently', () => {
	const shortVisits = { friendNumber: 2, joinCount: 10, timeTogetherMs: 20000 };
	const longVisits = { friendNumber: 1, joinCount: 2, timeTogetherMs: 100000 };
	expectSort('joinCount', longVisits, shortVisits);
	expectSort('timeTogether', shortVisits, longVisits);
	expectSort('joinCount', { friendNumber: 3, joinCount: 0 }, longVisits);
});

test('upstream #347 Last Activity sorts the Friend List independently of friend number', () => {
	const column = config(FriendList).columns.find((c) => c.id === 'lastActivity')!;
	expect(column.sortable).toBe(true);
	const older = { friendNumber: 2, lastActivity: '2026-02-01T00:00:00Z' };
	const newer = { friendNumber: 1, lastActivity: '2026-03-01T00:00:00Z' };
	expect(column.compare!(older, newer)).toBeLessThan(0);
	expect(column.compare!(newer, older)).toBeGreaterThan(0);
});

test('upstream #346 Moderation and Notifications remember their date sorts independently', () => {
	const moderation = config(Moderation).persistKey;
	const notifications = config(Notifications).persistKey;
	const oldest = [{ id: 'created', desc: false }];
	const newest = [{ id: 'created_at', desc: true }];
	writeTableState(moderation, { sorting: oldest });
	writeTableState(notifications, { sorting: newest });
	expect(readTableState(config(Moderation).persistKey).sorting).toEqual(oldest);
	writeTableState(moderation, { sorting: [] });
	expect(readTableState(config(Notifications).persistKey).sorting).toEqual(newest);
});
