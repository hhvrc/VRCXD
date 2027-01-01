import { describe, expect, test } from 'vitest';

const { HEATMAP_GREEN, HEATMAP_PURPLE, HOUR_LABELS, heatmapOption } = await import('../activity/charts.js');

// The original's buildHeatmapOption, which the user dialog's Activity tab and the Activity chart page
// each wrote out. The expected options are those two copies' output for the same input, written
// out before they became one builder.

const DAYS = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
const data: [number, number, number][] = [
	[0, 0, 0],
	[13, 2, 0.5],
	[23, 6, 1]
];

function oldOption(dark: boolean, scale: string[]) {
	return {
		tooltip: { confine: true, position: 'top' },
		grid: { top: 6, left: 42, right: 16, bottom: 32 },
		xAxis: { type: 'category', data: HOUR_LABELS, splitArea: { show: false }, axisLine: { show: false }, axisLabel: { interval: 2, fontSize: 10 }, axisTick: { show: false } },
		yAxis: { type: 'category', data: DAYS, inverse: true, splitArea: { show: false }, axisLabel: { fontSize: 11 }, axisTick: { show: false } },
		visualMap: {
			min: 0,
			max: 1,
			calculable: false,
			show: false,
			type: 'piecewise',
			dimension: 2,
			pieces: [
				{ min: 0, max: 0, color: dark ? 'hsl(220, 15%, 12%)' : 'hsl(210, 30%, 95%)' },
				{ gt: 0, lte: 0.2, color: scale[0] },
				{ gt: 0.2, lte: 0.4, color: scale[1] },
				{ gt: 0.4, lte: 0.6, color: scale[2] },
				{ gt: 0.6, lte: 0.8, color: scale[3] },
				{ gt: 0.8, lte: 1, color: scale[4] }
			]
		},
		series: [
			{
				type: 'heatmap',
				data,
				emphasis: { itemStyle: { borderColor: dark ? 'hsl(220, 15%, 18%)' : 'hsl(210, 18%, 78%)', borderWidth: 1.5, opacity: 0.92 } },
				itemStyle: { borderWidth: 1.5, borderColor: dark ? 'hsl(220, 15%, 8%)' : 'hsl(0, 0%, 100%)', borderRadius: 2 }
			}
		],
		backgroundColor: 'transparent'
	};
}

describe('heatmapOption', () => {
	test('the hour labels are 00:00 to 23:00', () => {
		expect(HOUR_LABELS).toHaveLength(24);
		expect([HOUR_LABELS[0], HOUR_LABELS[9], HOUR_LABELS[23]]).toEqual(['00:00', '09:00', '23:00']);
	});

	test('the colour scales are the ones both copies used', () => {
		expect(HEATMAP_GREEN.dark).toEqual(['hsl(160, 40%, 24%)', 'hsl(150, 48%, 32%)', 'hsl(142, 55%, 38%)', 'hsl(142, 65%, 46%)', 'hsl(142, 80%, 55%)']);
		expect(HEATMAP_GREEN.light).toEqual(['hsl(160, 40%, 82%)', 'hsl(155, 45%, 68%)', 'hsl(142, 55%, 55%)', 'hsl(142, 65%, 40%)', 'hsl(142, 76%, 30%)']);
		expect(HEATMAP_PURPLE.dark).toEqual(['hsl(260, 30%, 26%)', 'hsl(260, 42%, 36%)', 'hsl(260, 50%, 45%)', 'hsl(260, 60%, 54%)', 'hsl(260, 70%, 62%)']);
		expect(HEATMAP_PURPLE.light).toEqual(['hsl(260, 35%, 85%)', 'hsl(260, 42%, 70%)', 'hsl(260, 48%, 58%)', 'hsl(260, 55%, 48%)', 'hsl(260, 60%, 38%)']);
	});

	for (const dark of [true, false]) {
		test(`builds the option the copies built, ${dark ? 'dark' : 'light'}`, () => {
			const scale = dark ? HEATMAP_GREEN.dark : HEATMAP_GREEN.light;
			const option = heatmapOption({ dark, scale: HEATMAP_GREEN, dayLabels: DAYS, data, tooltip: () => '' });
			const { formatter, ...tooltip } = option.tooltip as { formatter: unknown };
			expect(typeof formatter).toBe('function');
			expect({ ...option, tooltip }).toEqual(oldOption(dark, scale));
		});
	}

	test('the tooltip is handed the hovered cell', () => {
		const option = heatmapOption({ dark: false, scale: HEATMAP_PURPLE, dayLabels: DAYS, data, tooltip: (hour, row) => `${DAYS[row]} ${HOUR_LABELS[hour]}` });
		const formatter = (option.tooltip as { formatter: (params: unknown) => string }).formatter;
		expect(formatter({ data: [13, 2, 0.5] })).toBe('Wed 13:00');
	});
});
