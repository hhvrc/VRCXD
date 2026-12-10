// Shared bits for the Charts pages: theme detection for ECharts/Sigma, the time formats the
// original drove from its hour12 setting, the tooltip markup both activity charts use and the
// hour-of-week heatmap.

import type { DefaultLabelFormatterCallbackParams, EChartsOption } from 'echarts';
import { appearance } from '#lib/settings/appearance.svelte.js';
import { escapeHtml, padZero, timeToText } from '#lib/helpers/format.js';

export function isDarkMode(): boolean {
	if (typeof document === 'undefined') return false;
	// The theme setting, so charts redraw when it changes. It also sets the root's `dark` class.
	if (appearance.isDarkMode) return true;
	// Custom CSS can darken a light theme; judge by the page background.
	const m = getComputedStyle(document.body).backgroundColor.match(/\d+(\.\d+)?/g);
	if (!m || m.length < 3) return false;
	const [r, g, b] = m.map(Number);
	return 0.2126 * r + 0.7152 * g + 0.0722 * b < 128;
}

/** A clock label: HH:mm, or hh:mm AM/PM with the 12-hour setting on, like the original's dayjs formats. */
function clockText(hours: number, rest: string): string {
	if (!appearance.dtHour12.value) return `${padZero(hours)}:${rest}`;
	return `${padZero(hours % 12 || 12)}:${rest} ${hours >= 12 ? 'PM' : 'AM'}`;
}

/** HH:mm or hh:mm A, like the original's dayjs formats. */
export function clock(date: Date, seconds = false): string {
	return clockText(date.getHours(), `${padZero(date.getMinutes())}${seconds ? `:${padZero(date.getSeconds())}` : ''}`);
}

/** A duration measured from midnight, as a clock label (the activity chart's x axis). */
export function clockFromMidnight(ms: number): string {
	return clockText(Math.floor(ms / 3600000) % 24, padZero(Math.floor((ms % 3600000) / 60000)));
}

export function startOfDay(date: Date): Date {
	return new Date(date.getFullYear(), date.getMonth(), date.getDate(), 0, 0, 0, 0);
}

export function endOfDay(date: Date): Date {
	return new Date(date.getFullYear(), date.getMonth(), date.getDate(), 23, 59, 59, 999);
}

/** The original's InstanceActivityTooltip: a colour bar beside name, time span and duration. */
export function activityTooltip(args: { color: string; displayName: string; icon: string; joinTime: Date; leaveTime: Date; durationMs: number }): string {
	return `<div style="display:flex;align-items:center">
	<div style="width:10px;height:55px;background-color:${args.color};margin-right:6px"></div>
	<div>
		<div>${escapeHtml(args.displayName)} ${escapeHtml(args.icon)}</div>
		<div>${clock(args.joinTime, true)} - ${clock(args.leaveTime, true)}</div>
		<div>${timeToText(args.durationMs, true)}</div>
	</div>
</div>`;
}

/** The heatmaps' hour axis: 00:00 to 23:00. */
export const HOUR_LABELS = Array.from({ length: 24 }, (_, index) => `${String(index).padStart(2, '0')}:00`);

type HeatmapScale = { dark: string[]; light: string[] };
/** The five steps of a heatmap's colour, from the least to the most. */
export const HEATMAP_GREEN: HeatmapScale = {
	dark: ['hsl(160, 40%, 24%)', 'hsl(150, 48%, 32%)', 'hsl(142, 55%, 38%)', 'hsl(142, 65%, 46%)', 'hsl(142, 80%, 55%)'],
	light: ['hsl(160, 40%, 82%)', 'hsl(155, 45%, 68%)', 'hsl(142, 55%, 55%)', 'hsl(142, 65%, 40%)', 'hsl(142, 76%, 30%)']
};
export const HEATMAP_PURPLE: HeatmapScale = {
	dark: ['hsl(260, 30%, 26%)', 'hsl(260, 42%, 36%)', 'hsl(260, 50%, 45%)', 'hsl(260, 60%, 54%)', 'hsl(260, 70%, 62%)'],
	light: ['hsl(260, 35%, 85%)', 'hsl(260, 42%, 70%)', 'hsl(260, 48%, 58%)', 'hsl(260, 55%, 48%)', 'hsl(260, 60%, 38%)']
};

/**
 * The original's buildHeatmapOption: hours across, days down, each cell [hour, day row, a share of
 * the peak from 0 to 1] coloured in five steps, and an empty cell in the background's shade.
 */
export function heatmapOption(args: {
	dark: boolean;
	scale: HeatmapScale;
	dayLabels: string[];
	data: [number, number, number][];
	tooltip: (hour: number, row: number) => string;
}): EChartsOption {
	const { dark, dayLabels, data, tooltip } = args;
	const scale = dark ? args.scale.dark : args.scale.light;
	return {
		tooltip: {
			confine: true,
			position: 'top',
			formatter: (params) => {
				const [hour, row] = (params as DefaultLabelFormatterCallbackParams).data as [number, number, number];
				return tooltip(hour, row);
			}
		},
		grid: { top: 6, left: 42, right: 16, bottom: 32 },
		xAxis: { type: 'category', data: HOUR_LABELS, splitArea: { show: false }, axisLine: { show: false }, axisLabel: { interval: 2, fontSize: 10 }, axisTick: { show: false } },
		yAxis: { type: 'category', data: dayLabels, inverse: true, splitArea: { show: false }, axisLabel: { fontSize: 11 }, axisTick: { show: false } },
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

export function truncateName(name: string, max = 20): string {
	return name.length > max ? `${name.slice(0, max)}...` : name;
}
