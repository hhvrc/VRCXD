import * as echarts from 'echarts';
import { isDarkMode } from '#lib/activity/charts.js';

/**
 * A chart that lives with its element: drawn at the given height in the page's theme, resized with
 * the element's width, and gone with the returned cleanup, as the original's activity charts are.
 * Apart from charts.ts so the pages that only format times do not load ECharts.
 */
export function mountChart(el: HTMLElement, option: echarts.EChartsOption, height: number, dark = isDarkMode()): () => void {
	const chart = echarts.init(el, dark ? 'dark' : undefined, { height });
	chart.setOption(option);
	const observer = new ResizeObserver((entries) => {
		for (const entry of entries) chart.resize({ width: entry.contentRect.width });
	});
	observer.observe(el);
	return () => {
		observer.disconnect();
		chart.dispose();
	};
}
