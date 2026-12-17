import { expect, test } from 'vitest';
import { avatarLayout, avatarWindow } from '../content/avatar-grid.js';

const plain = { tags: [] };
const tagged = { tags: [{ tag: 'favorite', color: null }] };
const avatars = Array.from({ length: 10000 }, (_, i) => i % 13 ? plain : tagged);

test('grid columns resize with the available width, card scale and spacing', () => {
	const wide = avatarLayout(avatars, 800, 0.6, 1);
	expect(wide.columns).toBe(6);
	expect(wide.columns * wide.cardWidth + (wide.columns - 1) * wide.gap).toBeCloseTo(800);
	expect(avatarLayout(avatars, 400, 0.6, 1).columns).toBe(3);
	expect(avatarLayout(avatars, 800, 0.9, 1).columns).toBe(4);
	expect(avatarLayout(avatars, 800, 0.6, 1.5).columns).toBe(5);
	expect(avatarLayout([plain], 800, 0.6, 1).cardWidth).toBe(120);
	expect(avatarLayout(avatars, 0, 0.6, 1).columns).toBe(1);
});

test('only a viewport and its overscan render, including taller tagged rows and the last partial row', () => {
	const layout = avatarLayout(avatars, 800, 0.6, 1);
	expect(layout.heights[0]).toBeGreaterThan(layout.heights[1]);
	expect(layout.height).toBe(layout.offsets.at(-1)! + layout.heights.at(-1)!);
	const first = avatarWindow(layout, 0, 600);
	expect(first.start).toBe(0);
	expect(first.end).toBeLessThan(100);
	const middle = avatarWindow(layout, layout.offsets[500], 600);
	expect(middle.start).toBe(495 * layout.columns);
	expect(middle.top).toBe(layout.offsets[495]);
	expect(middle.end - middle.start).toBeLessThan(120);
	const bottom = avatarWindow(layout, layout.height - 600, 600);
	expect(avatars.slice(bottom.start, bottom.end).at(-1)).toBe(avatars.at(-1));
	expect(bottom.end).toBeGreaterThanOrEqual(avatars.length);
	expect(bottom.end - bottom.start).toBeLessThan(100);
});

test('a stale scroll position after filtering or resizing still returns visible cards', () => {
	const short = avatarLayout([plain, tagged], 800, 0.6, 1);
	expect(avatarWindow(short, 100000, 600)).toMatchObject({ start: 0, end: 2, top: 0 });
	const empty = avatarLayout([], 800, 0.6, 1);
	expect(avatarWindow(empty, 100000, 600)).toEqual({ start: 0, end: 0, top: 0, heights: [] });
});
