import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { createRawSnippet, type Component } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, test, vi } from 'vitest';
import { replaceBioSymbols, timeAgo } from '../helpers/format.js';
import { m } from '../paraglide/messages.js';
import { locales } from '../paraglide/runtime.js';
import { languageClass } from '../people/user-display.js';
import { TABLE_DENSITIES } from '../settings/appearance.svelte.js';
import { tableDensityOptions } from '../settings/table-density.js';

// Items the ledger called client-only whose behaviour the client does have (docs/upstream-client-review.md).

vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((mocks) => mocks.vrchatAuthModule()));

const { default: Host } = await import('./fixtures/tooltip-render-host.svelte');
const { default: DataTable } = await import('../components/common/data-table.svelte');
const { default: SystemTab } = await import('../components/settings/system-tab.svelte');

const html = (component: unknown, props: Record<string, unknown> = {}) =>
	render(Host, { props: { component: component as Component<Record<string, unknown>>, props } }).body.replace(/<!--.*?-->/gs, '');
const source = (path: string) => readFileSync(fileURLToPath(new URL(`../../${path}`, import.meta.url)), 'utf8');

// Opening the Friend List took longer the more friends there were, as every one of them was drawn.
test('upstream #1406 a table draws the rows of its page and none of the others', () => {
	type Row = { id: number };
	let drawn = 0;
	const cell = createRawSnippet<[Row]>((row) => ({ render: () => (drawn++, `<span>friend ${row().id}</span>`) }));
	const rows = Array.from({ length: 5000 }, (_, id) => ({ id }));
	const body = html(DataTable, { rows, columns: [{ id: 'name', label: 'Name', cell }], persistKey: 'review', rowKey: (row: Row) => String(row.id), pageSize: 20 });
	expect(body.match(/friend \d+/g)).toHaveLength(20);
	expect(drawn).toBe(20);
});

// The legal notice still ended in the year before.
test('upstream #1602 the legal notice ends in the current year', () => {
	vi.useFakeTimers({ now: new Date(2031, 5, 1), toFake: ['Date'] });
	try {
		expect(html(SystemTab)).toMatch(/(?:©|&copy;) 2019-2031\s/);
	} finally {
		vi.useRealTimers();
	}
});

// Many languages a profile can list had no flag.
test('upstream #768 every language VRChat added has a flag that is drawn', () => {
	const css = source('app.css');
	const codes = 'mlt ind hrv heb afr ben bul cmn cym ell est fil gla gle hin hmn hye isl lav lit ltz mar mkd msa sco slk slv tel mri wuu yue tws asf nzs gsg epo tok'.split(' ');
	expect(codes.filter((code) => languageClass(code) === 'unknown' || !css.includes(`.flags.${languageClass(code)}`))).toEqual([]);
});

// Publishing a test world used up the one world a week the author had meant for another.
test('upstream #1680 Publish To Labs says it can be used once a week', () => {
	expect(m.dialog_world_actions_publish_to_labs({}, { locale: 'en' })).toMatch(/once per week \(7 days\)/);
	expect(source('lib/components/details/world-details.svelte')).toContain('m.dialog_world_actions_publish_to_labs()');
});

// The automatic status change was announced as "automaticly".
test('upstream #1398 no message says automaticly', () => {
	for (const locale of locales) {
		const messages = readFileSync(fileURLToPath(new URL(`../localization/${locale}.json`, import.meta.url)), 'utf8');
		expect(messages).not.toMatch(/automaticly/i);
	}
	expect(m.view_settings_general_automation_auto_state_change_switch_tooltip({}, { locale: 'en' })).toMatch(/^Automatically change status/);
});

// Upstream rewrote these helpers and promised the same output; this pins the output.
describe('upstream #1952 the simplified text helpers', () => {
	test('every look-alike VRChat makes users type goes back to its own character', () => {
		const pairs = '@＠ #＃ $＄ %％ &＆ =＝ +＋ /⁄ \\＼ ;; :˸ ,‚ ?？ !ǃ "＂ <≺ >≻ .․ ^＾ {｛ }｝ [［ ]］ (（ )） |｜ *∗'.split(' ');
		for (const [real, fake] of pairs) expect(replaceBioSymbols(`a${fake}b${fake}`)).toBe(`a${real}b${real}`);
		expect(replaceBioSymbols('two   spaces  ')).toBe('two spaces');
	});

	test('time ago gives the two largest units, one alone when the second is nothing', () => {
		const at = '2026-01-01T00:00:00Z';
		const after = (seconds: number) => timeAgo(at, Date.parse(at) + seconds * 1000);
		const [minute, hour, day, month, year] = [60, 3600, 86400, 2592000, 31536000];
		expect([0, 1, 12, 59, minute, 59 * minute].map(after)).toEqual(['-', '0 secs', '10 secs', '60 secs', '1 min', '59 mins']);
		expect([hour, hour + minute, 2 * hour + 5 * minute].map(after)).toEqual(['1 hour', '1 hour, 1 min', '2 hours, 5 mins']);
		expect([day, day + 2 * hour, month + day, year, 2 * year + 3 * month].map(after)).toEqual(['1 day', '1 day, 2 hours', '1 month, 1 day', '1 year', '2 years, 3 months']);
		expect(timeAgo(at, Date.parse(at) - 2 * hour * 1000)).toBe('2 hours');
		expect(timeAgo('not a date')).toBe('not a date');
	});
});

// The favorite groups' visibility was written in English whatever the language.
test('upstream #1645 a favorite group’s visibility is translated', () => {
	const view = source('lib/components/favorites/favorites-view.svelte');
	expect(view).toMatch(/public: m\.view_favorite_visibility_public/);
	expect(view).not.toMatch(/public: 'Public'/);
	expect([m.view_favorite_visibility_public, m.view_favorite_visibility_friends, m.view_favorite_visibility_private].map((say) => say({}, { locale: 'pt' }))).toEqual(['Público', 'Amigos', 'Privado']);
});

// Compact still left padding in every row, and the setting was not where the others are.
test('upstream #1833 every table density is offered, tallest first, each under its own name', () => {
	expect(tableDensityOptions.map((option) => option.value)).toEqual([...TABLE_DENSITIES]);
	expect(new Set(tableDensityOptions.map((option) => option.label)).size).toBe(TABLE_DENSITIES.length);
});
