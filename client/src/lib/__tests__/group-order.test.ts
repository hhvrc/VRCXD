import { describe, expect, it } from 'vitest';
import {
	canMoveGroups,
	canResetGroupOrder,
	compareByGroupVisibility,
	compareInGame,
	groupSortFor,
	moveGroupInOrder,
	normalizeGroupOrder,
	parseGroupOrder,
	visibilitySections
} from '#lib/groups/group-order.js';

describe('upstream #1079 the in-game group order', () => {
	it('reads the registry value, ending NUL and all', () => {
		expect(parseGroupOrder('["grp_a","grp_b"]\0')).toEqual(['grp_a', 'grp_b']);
		expect(parseGroupOrder('nope')).toEqual([]);
		expect(parseGroupOrder(null)).toEqual([]);
	});

	it('keeps saved ids still joined and appends new groups', () => {
		expect(normalizeGroupOrder(['c', 'x', 'a', 'c'], ['a', 'b', 'c'])).toEqual(['c', 'a', 'b']);
	});

	it('moves within range only', () => {
		const order = ['a', 'b', 'c'];
		expect(moveGroupInOrder(order, 'c', 0)).toBe(true);
		expect(order).toEqual(['c', 'a', 'b']);
		expect(moveGroupInOrder(order, 'c', -1)).toBe(false);
		expect(moveGroupInOrder(order, 'b', 3)).toBe(false);
		expect(moveGroupInOrder(order, 'z', 0)).toBe(false);
	});

	it('sorts ordered groups first', () => {
		expect(['z', 'b', 'a'].sort((x, y) => compareInGame(['a', 'b'], x, y))).toEqual(['a', 'b', 'z']);
	});
});

describe('the groups tab sorts and sections', () => {
	it('upstream #1976 sorts by visibility, Everyone then Friends then Hidden, ties by name', () => {
		const a = { name: 'Alpha', myMember: { visibility: 'friends' } };
		const b = { name: 'Beta', myMember: { visibility: 'friends' } };
		expect(compareByGroupVisibility(a, b)).toBeLessThan(0);
		expect(compareByGroupVisibility(b, a)).toBeGreaterThan(0);
	});

	it('upstream #1976 reads myMember over a stale memberVisibility, then memberVisibility, then visible', () => {
		const a = { name: 'a', memberVisibility: 'visible', myMember: { visibility: 'hidden' } };
		const b = { name: 'b', memberVisibility: 'friends' };
		const c = { name: 'c' };
		expect([a, b, c].sort(compareByGroupVisibility).map((g) => g.name)).toEqual(['c', 'b', 'a']);
	});

	it('upstream #1976 keeps In-Game Order and Visibility to your own page', () => {
		expect(groupSortFor('inGame', false)).toBe('alphabetical');
		expect(groupSortFor('visibility', false)).toBe('alphabetical');
		expect(groupSortFor('members', false)).toBe('members');
		expect(groupSortFor('visibility', true)).toBe('visibility');
	});

	it('upstream #1969 shows the move arrows only in the in-game order without a search', () => {
		expect(canMoveGroups('inGame', '')).toBe(true);
		expect(canMoveGroups('inGame', 'cat')).toBe(false);
		expect(canMoveGroups('alphabetical', '')).toBe(false);
	});

	it('upstream #1969 offers Reset Order only for another sort over every group', () => {
		expect(canResetGroupOrder('alphabetical', '')).toBe(true);
		expect(canResetGroupOrder('visibility', '  ')).toBe(true);
		expect(canResetGroupOrder('members', 'cat')).toBe(false);
		expect(canResetGroupOrder('inGame', '')).toBe(false);
	});

	it('upstream #663 #1310 groups by visibility into Everyone, Friends and Hidden, keeping the sort inside each', () => {
		const groups = [
			{ name: 'h1', memberVisibility: 'hidden' },
			{ name: 'v2', memberVisibility: 'visible' },
			{ name: 'v1' },
			{ name: 'f1', memberVisibility: 'friends' },
			{ name: 'h2', memberVisibility: 'hidden' }
		];
		const sections = visibilitySections(groups, (g) => g);
		expect(sections.map((s) => [s.visibility, s.items.map((g) => g.name)])).toEqual([
			['visible', ['v2', 'v1']],
			['friends', ['f1']],
			['hidden', ['h1', 'h2']]
		]);
	});
});
