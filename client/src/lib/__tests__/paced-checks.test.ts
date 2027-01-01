import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { findMissing, PacedRun } from '../people/paced-checks';

describe('PacedRun', () => {
	beforeEach(() => vi.useFakeTimers());
	afterEach(() => vi.useRealTimers());

	test('steps through the items with the pause between, and none after the last', async () => {
		const seen: string[] = [];
		const done = new PacedRun().each(['a', 'b', 'c'], async (id) => void seen.push(id), 1000);

		await vi.advanceTimersByTimeAsync(0);
		expect(seen).toEqual(['a']);
		await vi.advanceTimersByTimeAsync(1000);
		expect(seen).toEqual(['a', 'b']);
		await vi.advanceTimersByTimeAsync(2000);
		await done;
		expect(seen).toEqual(['a', 'b', 'c']);
		expect(vi.getTimerCount()).toBe(0);
	});

	test('cancelling ends the pause at once and takes no further step', async () => {
		const seen: string[] = [];
		const run = new PacedRun();
		const done = run.each(['a', 'b'], async (id) => void seen.push(id), 60_000);
		await vi.advanceTimersByTimeAsync(0);

		run.cancel();
		await done;

		expect(seen).toEqual(['a']);
		expect(vi.getTimerCount()).toBe(0);
	});

	test('a run cancelled before it starts does nothing', async () => {
		const run = new PacedRun();
		run.cancel();
		const seen: string[] = [];

		await run.each(['a'], async (id) => void seen.push(id), 1000);

		expect(seen).toEqual([]);
	});
});

describe('findMissing', () => {
	test('gives back the ids that do not exist, in order, and reports each step', async () => {
		const progress: [number, number][] = [];
		const missing = await findMissing(['a', 'b', 'c'], async (id) => id !== 'b', (c, t) => progress.push([c, t]), 500, async () => {});

		expect(missing).toEqual(['b']);
		expect(progress).toEqual([[1, 3], [2, 3], [3, 3]]);
	});

	test('pauses after a found id only, as the original does', async () => {
		const waits: number[] = [];

		await findMissing(['a', 'b', 'c'], async (id) => id === 'b', () => {}, 500, async (ms) => void waits.push(ms));

		expect(waits).toEqual([500]);
	});

	test('an empty group has nothing missing', async () => {
		expect(await findMissing([], async () => true, () => {})).toEqual([]);
	});
});
