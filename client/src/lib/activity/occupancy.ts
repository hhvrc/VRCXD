import type { EChartsOption } from 'echarts';
import type { DetailEntry } from '#lib/components/charts/instance-activity-detail.svelte';
import { clock } from '#lib/activity/charts.js';

export type Occupancy = {
	/** [instant, how many players from then on], in time order and ending at the window's end. */
	points: [number, number][];
	/** The most players at once, and when there were first that many. */
	peak: { count: number; at: number };
};

/**
 * How many players were in the instance at each moment of a time window (upstream #1936), from the
 * same stays the player bars show. A player whose stays overlap, as an incomplete log leaves them,
 * counts once, and one who leaves the moment another joins is not counted beside them.
 */
export function occupancy(entries: DetailEntry[], start: number, end: number): Occupancy {
	const changes = new Map<number, number>();
	const change = (at: number, by: number) => changes.set(at, (changes.get(at) ?? 0) + by);
	const leftAt = new Map<string, number>();
	for (const entry of [...entries].sort((a, b) => a.joinTime.getTime() - b.joinTime.getTime())) {
		const joined = Math.max(start, entry.joinTime.getTime(), leftAt.get(entry.userId) ?? start);
		const left = Math.min(end, entry.leaveTime.getTime());
		if (left <= joined) continue;
		change(joined, 1);
		change(left, -1);
		leftAt.set(entry.userId, left);
	}

	const points: [number, number][] = [];
	const peak = { count: 0, at: start };
	let count = 0;
	if (!changes.has(start)) points.push([start, 0]);
	// Everyone still there leaves the record at the end of the window, not the instance.
	for (const [at, by] of [...changes].filter(([at]) => at < end).sort((a, b) => a[0] - b[0])) {
		if (by === 0) continue;
		count += by;
		points.push([at, count]);
		if (count > peak.count) Object.assign(peak, { count, at });
	}
	points.push([end, count]);
	return { points, peak };
}

/** How many players were there at an instant: the last change at or before it. */
export function countAt(points: Occupancy['points'], at: number): number {
	return points.findLast(([from]) => from <= at)?.[1] ?? 0;
}

/** The occupancy as a stepped line under the player bars, on their time axis. */
export function occupancyOption({ points }: Occupancy, playersText: (count: number) => string): EChartsOption {
	const start = points[0][0];
	return {
		tooltip: {
			trigger: 'axis',
			// The pointer follows the mouse, not the nearest change, so it reads any moment.
			axisPointer: { type: 'line', snap: false },
			formatter: (params: unknown) => {
				const at = Number((params as { axisValue: number }[])[0]?.axisValue) + start;
				return `${clock(new Date(at), true)}<br>${playersText(countAt(points, at))}`;
			}
		},
		grid: { top: 10, left: 160, right: 90, bottom: 30 },
		xAxis: {
			type: 'value',
			min: 0,
			max: points[points.length - 1][0] - start,
			axisLabel: { formatter: (value: number) => clock(new Date(value + start)) },
			splitLine: { lineStyle: { type: 'dashed' } }
		},
		yAxis: { type: 'value', min: 0, minInterval: 1 },
		series: [{ type: 'line', step: 'end', symbol: 'none', areaStyle: { opacity: 0.2 }, data: points.map(([at, count]) => [at - start, count]) }],
		backgroundColor: 'transparent'
	};
}
