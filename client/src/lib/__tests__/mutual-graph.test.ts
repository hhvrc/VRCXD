import { describe, expect, test, vi } from 'vitest';
import {
	applyCommunitySeparation,
	applyEdgeCurvature,
	assignCommunitiesAndColors,
	buildMutualGraph,
	hoveredFriendLabel,
	clamp,
	COLORS_PALETTE,
	ensureMutualSharing,
	pickerItems,
	serializeGraph,
	toMutualMap,
	truncateLabel,
	type MutualMap
} from '../activity/mutual-graph.js';

const map = (entries: Record<string, string[]>): MutualMap => new Map(Object.entries(entries));

// The original's Mutual Friend Network graph.
describe('mutual graph', () => {
	test('upstream #1639 the hovered bubble includes the number of distinct visible connections', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b', 'usr_c', 'usr_d'], usr_b: ['usr_a'] }), ['usr_d']);
		expect(hoveredFriendLabel('Alice', new Set(graph.neighbors('usr_a')))).toBe('Alice (2)');
	});

	test('upstream #1491 each friend and mutual friend is a node, each pair one edge', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b', 'usr_c'], usr_b: ['usr_a'] }), []);
		expect(graph.nodes().sort()).toEqual(['usr_a', 'usr_b', 'usr_c']);
		expect(graph.edges().sort()).toEqual(['usr_a__usr_b', 'usr_a__usr_c']);
	});

	test('excluded friends and their edges are left out, as are self loops and empty ids', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b', 'usr_a', ''], usr_b: ['usr_c'] }), ['usr_c']);
		expect(graph.nodes().sort()).toEqual(['usr_a', 'usr_b']);
		expect(graph.size).toBe(1);
	});

	// One account that everybody is friends with made a single blob of the whole graph.
	test('upstream #1521 a hidden account goes with its links, and the groups among the others stay', () => {
		const friends = map({ usr_hub: ['usr_a', 'usr_b', 'usr_c', 'usr_d'], usr_a: ['usr_b', 'usr_hub'], usr_c: ['usr_d', 'usr_hub'] });
		const graph = buildMutualGraph(friends, ['usr_hub']);
		expect(graph.nodes().sort()).toEqual(['usr_a', 'usr_b', 'usr_c', 'usr_d']);
		expect(graph.edges().sort()).toEqual(['usr_a__usr_b', 'usr_c__usr_d']);
	});

	test('nodes are sized 4 to 22 by degree and labelled with the name', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b', 'usr_c'] }), [], { usr_a: 'Alice' });
		expect(graph.getNodeAttribute('usr_a', 'size')).toBe(22);
		expect(graph.getNodeAttribute('usr_b', 'size')).toBe(13);
		expect(graph.getNodeAttribute('usr_a', 'label')).toBe('Alice');
		expect(graph.getNodeAttribute('usr_b', 'label')).toBe('usr_b');
	});

	test('nodes carry their fetch meta', () => {
		const graph = buildMutualGraph(map({ usr_a: [] }), [], {}, { usr_a: { lastFetchedAt: '2026-01-01T00:00:00Z', optedOut: true } });
		expect(graph.getNodeAttributes('usr_a')).toMatchObject({ optedOut: true, lastFetchedAt: '2026-01-01T00:00:00Z', size: 4 });
	});

	test('labels over 20 characters are cut, an empty one is Unknown', () => {
		expect(truncateLabel('a'.repeat(25))).toBe(`${'a'.repeat(20)}…`);
		expect(truncateLabel('short')).toBe('short');
		expect(truncateLabel('')).toBe('Unknown');
	});

	test('upstream #1532 settings are held to their range', () => {
		expect(clamp(5, 8, 240)).toBe(8);
		expect(clamp(500, 8, 240)).toBe(240);
		expect(clamp(Number.NaN, 8, 240)).toBe(8);
	});

	test('a snapshot reads as a map, and the graph serializes for the worker', () => {
		const mutuals = toMutualMap({ friends: { usr_a: ['usr_b'] }, meta: {}, names: {}, optedOut: false, fetch: {} as never });
		const { nodes, edges } = serializeGraph(buildMutualGraph(mutuals, []));
		expect(nodes.map((n) => n.id)).toEqual(['usr_a', 'usr_b']);
		expect(edges).toEqual([{ key: 'usr_a__usr_b', source: 'usr_a', target: 'usr_b', attributes: { size: 0.75 } }]);
	});

	test('upstream #1532 every edge gets the curvature, held to 0.2 at most', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b'] }), []);
		applyEdgeCurvature(graph, 0.5);
		expect(graph.getEdgeAttribute('usr_a__usr_b', 'curvature')).toBe(0.2);
	});

	test('every node gets a community and a palette colour', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b', 'usr_c'], usr_b: ['usr_c'], usr_d: ['usr_e'] }), []);
		assignCommunitiesAndColors(graph);
		graph.forEachNode((_node, attrs) => {
			expect(attrs.community).toBeDefined();
			expect(COLORS_PALETTE).toContain(attrs.color);
		});
		expect(graph.getNodeAttribute('usr_d', 'community')).toBe(graph.getNodeAttribute('usr_e', 'community'));
		expect(graph.getNodeAttribute('usr_a', 'community')).not.toBe(graph.getNodeAttribute('usr_d', 'community'));
	});

	test('upstream #1532 community separation pushes each community away from the centre', () => {
		const graph = buildMutualGraph(map({ usr_a: ['usr_b'], usr_c: ['usr_d'] }), []);
		const place = { usr_a: [-10, 0, 1], usr_b: [-10, 0, 1], usr_c: [10, 0, 2], usr_d: [10, 0, 2] } as const;
		for (const [id, [x, y, community]] of Object.entries(place)) graph.mergeNodeAttributes(id, { x, y, community });
		applyCommunitySeparation(graph, 0);
		expect(graph.getNodeAttribute('usr_a', 'x')).toBe(-10);
		applyCommunitySeparation(graph, 1);
		expect(graph.getNodeAttribute('usr_a', 'x')).toBe(-110);
		expect(graph.getNodeAttribute('usr_c', 'x')).toBe(110);
		expect(graph.getNodeAttribute('usr_c', 'y')).toBe(0);
	});
});

describe('mutual graph pickers', () => {
	test('every friend and mutual friend but the account, once each, by name', () => {
		const items = pickerItems(map({ usr_b: ['usr_me', 'usr_c'], usr_c: ['usr_b'] }), { usr_b: 'Bob', usr_c: 'Carol' }, 'usr_me');
		expect(items).toEqual([
			{ value: 'usr_b', label: 'Bob' },
			{ value: 'usr_c', label: 'Carol' }
		]);
	});

	test('nothing before the snapshot is read', () => {
		expect(pickerItems(null, {}, 'usr_me')).toEqual([]);
		expect(pickerItems(map({ usr_b: [] }), undefined, 'usr_me')).toEqual([]);
	});
});

// Upstream 8bccac4e: opening the graph or starting a fetch while opted out asks to turn sharing on.
// Upstream issue 1978: with Show Mutual Friends off, Fetch Again could not be pressed and nothing said
// why. It asks to turn sharing on instead.
describe('upstream #1978 mutual sharing prompt', () => {
	test('sharing on: no question, the fetch goes ahead', async () => {
		const ask = vi.fn(async () => true);
		const enable = vi.fn(async () => {});
		expect(await ensureMutualSharing(false, ask, enable)).toBe(true);
		expect(ask).not.toHaveBeenCalled();
		expect(enable).not.toHaveBeenCalled();
	});

	test('opted out and the user agrees: sharing is turned on, then the fetch goes ahead', async () => {
		const enable = vi.fn(async () => {});
		expect(await ensureMutualSharing(true, async () => true, enable)).toBe(true);
		expect(enable).toHaveBeenCalledOnce();
	});

	test('opted out and the user declines: nothing changes and no fetch', async () => {
		const enable = vi.fn(async () => {});
		expect(await ensureMutualSharing(true, async () => false, enable)).toBe(false);
		expect(enable).not.toHaveBeenCalled();
	});

	test('a failure to turn sharing on reaches the caller', async () => {
		await expect(ensureMutualSharing(true, async () => true, async () => { throw new Error('refused'); })).rejects.toThrow('refused');
	});
});
