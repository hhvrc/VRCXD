import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';

// Upstream issues and PRs about the group calendar, as server renders of its dialog.

vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/components/ui/dialog/index.js', async () => {
	const { default: Passthrough } = await import('./fixtures/passthrough.svelte');
	return { Root: Passthrough, Content: Passthrough, Header: Passthrough, Title: Passthrough };
});

const { default: CalendarDialog } = await import('../components/tools/calendar-dialog.svelte');
const { appearance } = await import('../settings/appearance.svelte.js');
const { m } = await import('../paraglide/messages.js');

const draw = () => render(CalendarDialog, { props: { open: true } }).body;

/** The month grid's day buttons, with whether each is greyed as another month's or highlighted. */
const days = (body: string) =>
	[...body.matchAll(/<button type="button" class="([^"]*\bsize-12\b[^"]*)"[^>]*>(?:\s|<!--[^>]*-->)*(\d+)/g)].map(([, classes, day]) => ({
		day: Number(day),
		greyed: classes.includes('text-muted-foreground/50'),
		selected: / bg-primary /.test(classes)
	}));

beforeEach(() => {
	// A zone far enough from UTC that reading a day as UTC lands on the day before or after.
	vi.stubEnv('TZ', 'Pacific/Auckland');
	vi.useFakeTimers();
});
afterEach(() => {
	vi.useRealTimers();
	vi.unstubAllEnvs();
});

// The last day of every month was drawn as part of the next one, and the day marked as today was
// the one before it.
describe('upstream #1339 #1342 the days of the group calendar', () => {
	test.each([
		['just after midnight on the first', new Date(Date.UTC(2025, 6, 31, 12, 30)), 1],
		['late on the last day', new Date(Date.UTC(2025, 7, 31, 11, 30)), 31]
	])('are this month’s own and today’s is the one marked, %s', (_, now, today) => {
		vi.setSystemTime(now);
		const grid = days(draw());
		expect(grid).toHaveLength(42);
		// August 2025 starts on a Friday.
		expect(grid.filter((d) => !d.greyed).map((d) => d.day)).toEqual(Array.from({ length: 31 }, (_, i) => i + 1));
		expect(grid.filter((d) => d.selected)).toEqual([{ day: today, greyed: false, selected: true }]);
	});
});

// The days sat under the wrong weekdays on a PC whose week starts on Monday.
describe('upstream #1349 the days of the group calendar under their weekday', () => {
	test.each([
		[1, ['Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa', 'Su']],
		[0, ['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa']],
		[6, ['Sa', 'Su', 'Mo', 'Tu', 'We', 'Th', 'Fr']]
	] as const)('each column holds its heading’s weekday, with Week Starts On %s', (weekStartsOn, expected) => {
		const before = appearance.weekStartsOn.value;
		appearance.weekStartsOn.value = weekStartsOn;
		try {
			// June 2025 starts on a Sunday and ends on a Monday.
			vi.setSystemTime(new Date(2025, 5, 15, 12));
			const body = draw();
			const headings = [...body.matchAll(/<div class="text-sm text-muted-foreground">(\w\w)<\/div>/g)].map(([, day]) => day);
			expect(headings).toEqual(expected);
			const grid = days(body);
			for (let i = 0; i < grid.length; i++) if (!grid[i].greyed) expect(new Date(2025, 5, grid[i].day).getDay(), `June ${grid[i].day}`).toBe((weekStartsOn + i) % 7);
			expect(grid.filter((d) => !d.greyed)).toHaveLength(30);
		} finally {
			appearance.weekStartsOn.value = before;
		}
	});
});

// The Tools page and the group calendar were English in every language.
describe('upstream #1375 the group calendar in another language', () => {
	test('the view switch and the empty list are in that language', () => {
		const language = appearance.appLanguage.value;
		appearance.appLanguage.value = 'ja';
		try {
			const body = draw();
			expect(body).toContain(m.dialog_group_calendar_header());
			expect(body).toContain(m.dialog_group_calendar_list_view());
			expect(body).not.toContain('List View');
			expect(body).toContain('月');
			expect(body).not.toMatch(/>(Su|Mo|Tu)</);
		} finally {
			appearance.appLanguage.value = language;
		}
	});
});
