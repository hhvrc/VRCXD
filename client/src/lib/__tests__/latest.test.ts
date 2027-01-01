import { describe, expect, test } from 'vitest';
import { Latest } from '../helpers/latest.js';

describe('Latest', () => {
	test('a request is current until another starts', () => {
		const latest = new Latest();
		const first = latest.start();
		expect(first()).toBe(true);
		const second = latest.start();
		expect([first(), second()]).toEqual([false, true]);
	});

	test('cancel makes every request under way stale', () => {
		const latest = new Latest();
		const pending = latest.start();
		latest.cancel();
		expect(pending()).toBe(false);
		expect(latest.start()()).toBe(true);
	});

	test('current joins the request under way without making it stale', () => {
		const latest = new Latest();
		const started = latest.start();
		const joined = latest.current();
		expect([started(), joined()]).toEqual([true, true]);
		latest.start();
		expect([started(), joined()]).toEqual([false, false]);
	});

	test('each instance counts on its own', () => {
		const a = new Latest();
		const b = new Latest();
		const fromA = a.start();
		b.start();
		expect(fromA()).toBe(true);
	});
});
