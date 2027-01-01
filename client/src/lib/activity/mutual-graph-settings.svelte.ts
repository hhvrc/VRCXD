import {
	clamp,
	COMMUNITY_SEPARATION_MAX,
	COMMUNITY_SEPARATION_MIN,
	EDGE_CURVATURE_MAX,
	EDGE_CURVATURE_MIN,
	LAYOUT_DEFAULTS,
	LAYOUT_ITERATIONS_MAX,
	LAYOUT_ITERATIONS_MIN,
	LAYOUT_SPACING_MAX,
	LAYOUT_SPACING_MIN
} from '#lib/activity/mutual-graph.js';
import { Setting } from '#lib/settings/setting.svelte.js';

// Beside the graph code rather than in settings/page-settings.svelte.ts, so the pages that read
// those settings do not load graphology.

// A stored value outside the slider's range is brought into it, on read and on write.
const bounded = (key: string, fallback: number, min: number, max: number) => new Setting<number>(key, fallback, (value) => clamp(value as number, min, max));

/** The Mutual Friends graph's layout options (the original's MutualFriends.vue watchers). */
export function mutualGraphSettings() {
	return {
		iterations: bounded('VRCX_MutualGraphLayoutIterations', LAYOUT_DEFAULTS.layoutIterations, LAYOUT_ITERATIONS_MIN, LAYOUT_ITERATIONS_MAX),
		spacing: bounded('VRCX_MutualGraphLayoutSpacing', LAYOUT_DEFAULTS.layoutSpacing, LAYOUT_SPACING_MIN, LAYOUT_SPACING_MAX),
		curvature: bounded('VRCX_MutualGraphEdgeCurvature', LAYOUT_DEFAULTS.edgeCurvature, EDGE_CURVATURE_MIN, EDGE_CURVATURE_MAX),
		separation: bounded('VRCX_MutualGraphCommunitySeparation', LAYOUT_DEFAULTS.communitySeparation, COMMUNITY_SEPARATION_MIN, COMMUNITY_SEPARATION_MAX),
		excluded: new Setting<string[]>('VRCX_MutualGraphExcludedFriends', [])
	};
}
