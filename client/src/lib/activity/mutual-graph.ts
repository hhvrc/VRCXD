import Graph from 'graphology';
import louvain from 'graphology-communities-louvain';
import type { MutualGraphSnapshot } from '#lib/api/types.js';

// The graph of the original's Mutual Friend Network (MutualFriendsGraph), without the page: the
// friends and the friends they share as an undirected graph, node size by degree, Louvain
// communities for colour, the community separation and edge curvature settings, and the friend
// pickers' list. The page runs the layout worker and Sigma over it.

/** A friend's id and the mutual friends they share with the account. */
export type MutualMap = Map<string, string[]>;
export type NodeMeta = MutualGraphSnapshot['meta'][string];

export const MAX_LABEL_NAME_LENGTH = 20;
export const COLORS_PALETTE = ['#5470c6', '#91cc75', '#fac858', '#ee6666', '#73c0de', '#3ba272', '#fc8452', '#9a60b4', '#ea7ccc'];
export const LAYOUT_ITERATIONS_MIN = 300;
export const LAYOUT_ITERATIONS_MAX = 1500;
export const LAYOUT_SPACING_MIN = 8;
export const LAYOUT_SPACING_MAX = 240;
export const EDGE_CURVATURE_MIN = 0;
export const EDGE_CURVATURE_MAX = 0.2;
export const COMMUNITY_SEPARATION_MIN = 0;
export const COMMUNITY_SEPARATION_MAX = 3;
export const LAYOUT_DEFAULTS = { layoutIterations: 800, layoutSpacing: 60, edgeCurvature: 0.1, communitySeparation: 0 };

/** A setting within its slider's range; anything not a number is the minimum. */
export function clamp(value: number, min: number, max: number): number {
	const normalized = Number.isFinite(value) ? value : min;
	return Math.min(max, Math.max(min, normalized));
}

export function hoveredFriendLabel(label: string, neighbors: ReadonlySet<string>): string {
	return `${label} (${neighbors.size})`;
}

export function truncateLabel(text: string): string {
	if (!text) return 'Unknown';
	return text.length > MAX_LABEL_NAME_LENGTH ? `${text.slice(0, MAX_LABEL_NAME_LENGTH)}…` : text;
}

export function toMutualMap(snapshot: MutualGraphSnapshot): MutualMap {
	return new Map(Object.entries(snapshot.friends));
}

/**
 * Every friend and mutual friend not excluded as a node, labelled with their name (truncated) and
 * sized 4 to 22 by how many of the others they share, each pair joined once. Nodes carry their
 * fetch meta (opted out, last fetched) for the page to draw.
 */
export function buildMutualGraph(mutualMap: MutualMap, excluded: Iterable<string>, names: Record<string, string> = {}, meta: Record<string, NodeMeta> = {}): Graph {
	const graph = new Graph({ type: 'undirected', multi: false, allowSelfLoops: false });
	const excludeSet = new Set(excluded);
	const nodeDegree = new Map<string, number>();
	const ensureNode = (id: string) => {
		if (!id || excludeSet.has(id)) return;
		if (!graph.hasNode(id)) {
			graph.addNode(id);
			nodeDegree.set(id, 0);
		}
	};
	const addEdge = (source: string, target: string) => {
		if (!source || !target || source === target) return;
		if (excludeSet.has(source) || excludeSet.has(target)) return;
		const [a, b] = [source, target].sort();
		const key = `${a}__${b}`;
		if (graph.hasEdge(key)) return;
		graph.addEdgeWithKey(key, a, b, { size: 0.75 });
		nodeDegree.set(a, (nodeDegree.get(a) || 0) + 1);
		nodeDegree.set(b, (nodeDegree.get(b) || 0) + 1);
	};
	for (const [friendId, mutuals] of mutualMap.entries()) {
		ensureNode(friendId);
		for (const id of mutuals) {
			ensureNode(id);
			addEdge(friendId, id);
		}
	}
	const nodeIds = graph.nodes();
	const maxDegree = nodeIds.reduce((max, id) => Math.max(max, nodeDegree.get(id) || 0), 0);
	for (const id of nodeIds) {
		const degree = nodeDegree.get(id) || 0;
		const attrs: Record<string, unknown> = {
			label: truncateLabel(names[id] || id),
			size: 4 + (maxDegree ? (degree / maxDegree) * 18 : 0)
		};
		const m = meta[id];
		if (m) {
			attrs.optedOut = m.optedOut;
			attrs.lastFetchedAt = m.lastFetchedAt;
		}
		graph.mergeNodeAttributes(id, attrs);
	}
	return graph;
}

/** The graph as plain nodes and edges, for the layout worker. */
export function serializeGraph(graph: Graph) {
	const nodes: { id: string; attributes: Record<string, unknown> }[] = [];
	graph.forEachNode((id, attributes) => nodes.push({ id, attributes: { ...attributes } }));
	const edges: { key: string; source: string; target: string; attributes: Record<string, unknown> }[] = [];
	graph.forEachEdge((key, attributes, source, target) => edges.push({ key, source, target, attributes: { ...attributes } }));
	return { nodes, edges };
}

export function applyEdgeCurvature(graph: Graph, edgeCurvature: number) {
	const curvature = clamp(edgeCurvature, EDGE_CURVATURE_MIN, EDGE_CURVATURE_MAX);
	graph.forEachEdge((edge) => graph.mergeEdgeAttributes(edge, { curvature }));
}

/** Pushes each community away from the graph's centre, 100 units per step of separation. */
export function applyCommunitySeparation(graph: Graph, separation: number) {
	if (separation <= 0) return;
	const communities = new Map<unknown, { nodes: { node: string; x: number; y: number }[]; cx: number; cy: number }>();
	graph.forEachNode((node, attrs) => {
		const cid = attrs.community;
		if (cid === undefined) return;
		if (!communities.has(cid)) communities.set(cid, { nodes: [], cx: 0, cy: 0 });
		communities.get(cid)!.nodes.push({ node, x: attrs.x, y: attrs.y });
	});
	for (const data of communities.values()) {
		let sx = 0;
		let sy = 0;
		for (const n of data.nodes) {
			sx += n.x;
			sy += n.y;
		}
		data.cx = sx / data.nodes.length;
		data.cy = sy / data.nodes.length;
	}
	let gcx = 0;
	let gcy = 0;
	let total = 0;
	for (const data of communities.values()) {
		gcx += data.cx * data.nodes.length;
		gcy += data.cy * data.nodes.length;
		total += data.nodes.length;
	}
	gcx /= total;
	gcy /= total;
	for (const data of communities.values()) {
		const dx = data.cx - gcx;
		const dy = data.cy - gcy;
		const dist = Math.sqrt(dx * dx + dy * dy) || 1;
		const pushX = (dx / dist) * separation * 100;
		const pushY = (dy / dist) * separation * 100;
		for (const n of data.nodes) graph.mergeNodeAttributes(n.node, { x: n.x + pushX, y: n.y + pushY });
	}
}

/** Louvain communities, each coloured from the palette in the order of its id. */
export function assignCommunitiesAndColors(graph: Graph) {
	const communities = louvain(graph) as Record<string, number>;
	const ids = Array.from(new Set(Object.values(communities)));
	ids.sort((a, b) => String(a).localeCompare(String(b)));
	const idToIndex = new Map(ids.map((id, i) => [id, i]));
	graph.forEachNode((node) => {
		const communityId = communities[node];
		const idx = idToIndex.get(communityId) ?? 0;
		graph.setNodeAttribute(node, 'community', communityId);
		graph.setNodeAttribute(node, 'color', COLORS_PALETTE[idx % COLORS_PALETTE.length]);
	});
}

/** The Go to and Exclude pickers: every friend and mutual friend but the account, once each, by name. */
export function pickerItems(mutualMap: MutualMap | null, names: Record<string, string> | undefined, me: string | null | undefined): { value: string; label: string }[] {
	if (!mutualMap || !names) return [];
	const seen = new Set<string>();
	const items: { value: string; label: string }[] = [];
	for (const [friendId, mutuals] of mutualMap.entries()) {
		if (friendId === me || seen.has(friendId)) continue;
		seen.add(friendId);
		items.push({ value: friendId, label: names[friendId] || friendId });
		for (const id of mutuals) {
			if (!id || id === me || seen.has(id)) continue;
			seen.add(id);
			items.push({ value: id, label: names[id] || id });
		}
	}
	items.sort((a, b) => a.label.localeCompare(b.label));
	return items;
}

/**
 * The original's promptEnableMutualFriendsSharing (upstream 8bccac4e): an account that opted out
 * of mutual friends sharing is asked to turn it back on instead of being stopped. Whether the
 * fetch may go ahead: yes when sharing is on, or when the user said yes and it was turned on. A
 * failure to turn it on is thrown to the caller, which shows it.
 */
export async function ensureMutualSharing(optedOut: boolean, ask: () => Promise<boolean>, enable: () => Promise<void>): Promise<boolean> {
	if (!optedOut) return true;
	if (!(await ask())) return false;
	await enable();
	return true;
}
