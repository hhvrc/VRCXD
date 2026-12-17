import { beforeEach, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';
import type { Column } from '../components/common/data-table.svelte';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

// Capture the table configuration the page actually passes, before any API calls run.
type Friend = { friendNumber: number; lastActivity: string };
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
