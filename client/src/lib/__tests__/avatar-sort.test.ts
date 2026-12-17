import { expect, test } from 'vitest';
import type { OwnAvatar } from '../api/types.js';
import { sortAvatars } from '../avatars/avatar-sort.js';

function row(id: string, performancePc: string | null, version: number): OwnAvatar {
	return {
		avatar: { id, name: id, performancePc, version, isStub: false, tags: [], platforms: [] },
		isCurrent: false, tags: [], timeSpentMs: 0
	};
}

test('performance sorting keeps ties in their original order and leaves the grid untouched', () => {
	const items = [row('B', 'Poor', 2), row('A', 'Good', 11), row('C', 'Poor', 4), row('D', null, 3)];
	const ids = (rows: OwnAvatar[]) => rows.map((r) => r.avatar.id);
	expect(ids(sortAvatars(items, 'pcPerf', false))).toEqual(['D', 'A', 'B', 'C']);
	expect(ids(sortAvatars(items, 'pcPerf', true))).toEqual(['B', 'C', 'A', 'D']);
	expect(ids(sortAvatars(items, 'version', false))).toEqual(['B', 'D', 'C', 'A']);
	expect(ids(items)).toEqual(['B', 'A', 'C', 'D']);
});
