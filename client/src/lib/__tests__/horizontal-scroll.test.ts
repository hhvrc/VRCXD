import { describe, expect, it } from 'vitest';
import { fadeMask, pageStep, scrollEdges, wheelScroll } from '../helpers/horizontal-scroll.js';

// The sideways rows of upstream abf9e821 (the game log sessions' filters) and 355fd3c2 (Explore
// Instances' shelf tabs).
describe('horizontal scroll rows', () => {
	it('knows which edges have more beyond them', () => {
		expect(scrollEdges(0, 300, 300)).toEqual({ left: false, right: false });
		expect(scrollEdges(0, 300, 800)).toEqual({ left: false, right: true });
		expect(scrollEdges(250, 300, 800)).toEqual({ left: true, right: true });
		expect(scrollEdges(500, 300, 800)).toEqual({ left: true, right: false });
		// A fractional scroll position one pixel short of the end counts as the end, as upstream.
		expect(scrollEdges(499.5, 300, 800)).toEqual({ left: true, right: false });
	});

	it('fades only the edges with more beyond them', () => {
		expect(fadeMask({ left: false, right: false })).toBeNull();
		expect(fadeMask({ left: false, right: true })).toBe('linear-gradient(to right, black, black calc(100% - 2rem), transparent)');
		expect(fadeMask({ left: true, right: false })).toBe('linear-gradient(to right, transparent, black 2rem, black)');
		expect(fadeMask({ left: true, right: true })).toBe('linear-gradient(to right, transparent, black 2rem, black calc(100% - 2rem), transparent)');
	});

	it('turns the wheel into sideways scrolling only when the row overflows', () => {
		expect(wheelScroll(0, 100, 300, 800)).toBe(100);
		expect(wheelScroll(0, -40, 300, 800)).toBe(-40);
		expect(wheelScroll(0, 100, 300, 300)).toBeNull();
		// A trackpad's sideways swipe is left to the browser.
		expect(wheelScroll(60, 10, 300, 800)).toBeNull();
	});

	it('pages most of a row at a time', () => {
		expect(pageStep(500, 1)).toBe(400);
		expect(pageStep(500, -1)).toBe(-400);
	});
});
