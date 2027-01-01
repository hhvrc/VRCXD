import { describe, expect, test } from 'vitest';
import { friendSetChanged } from '../people/friend-set-change.js';

const f = (userId: string) => ({ userId });

// The Friend List page reads GET friends/details again when someone is added or removed, which the
// original's friendship event said and the friends topic's list now says.
describe('friendSetChanged', () => {
	test('a friend added or removed is a change', () => {
		expect(friendSetChanged([f('usr_a')], [f('usr_a'), f('usr_b')])).toBe(true);
		expect(friendSetChanged([f('usr_a'), f('usr_b')], [f('usr_a')])).toBe(true);
	});

	test('one friend replaced by another at the same size is a change', () => {
		expect(friendSetChanged([f('usr_a'), f('usr_b')], [f('usr_a'), f('usr_c')])).toBe(true);
	});

	test('a friend moving, going offline or the order changing is not', () => {
		expect(friendSetChanged([f('usr_a'), f('usr_b')], [f('usr_b'), f('usr_a')])).toBe(false);
		expect(friendSetChanged([f('usr_a')], [f('usr_a')])).toBe(false);
	});

	test('the first list has no earlier one to differ from, so it is not a change', () => {
		expect(friendSetChanged(undefined, [f('usr_a')])).toBe(false);
	});

	test('the last friend leaving is a change', () => {
		expect(friendSetChanged([f('usr_a')], [])).toBe(true);
	});
});
