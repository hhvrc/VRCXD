import { expect, test } from 'vitest';
import { replaceWatches, watchOptions } from '#lib/notifications/speech-watches.js';

test('speech watches keep other events and allow removing unavailable friends', () => {
	const existing = [{ userId: 'usr_a', kind: 'Online' }];
	const both = replaceWatches(existing, 'invite', ['usr_b', 'usr_b']);
	expect(both).toHaveLength(2);
	expect(watchOptions([{ userId: 'usr_b', displayName: 'B' }], both, 'Unavailable')).toEqual([
		{ value: 'usr_b', label: 'B' }, { value: 'usr_a', label: 'Unavailable usr_a' }
	]);
	expect(replaceWatches(both, 'Online', [])).toEqual([{ userId: 'usr_b', kind: 'invite' }]);
	expect(replaceWatches(existing, 'invite', Array.from({ length: 64 }, (_, i) => 'usr_' + i))).toBe(existing);
});
