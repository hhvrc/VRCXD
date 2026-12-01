import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { LOAD_ALL_DELAY_MS, MemberLoadAll } from '../groups/member-load-all.svelte.js';

// The original's Pause member loading (b83d03cb): while "load all members" runs, the refresh button
// is a pause, and pressing it again goes on from where the load stopped.

/** A member list of `pages` pages, as the Members tabs keep one. */
function list(pages: number) {
	const state = { loading: false, done: false, open: true, offset: 0, restarts: 0, read: [] as number[] };
	const loadAll: MemberLoadAll = new MemberLoadAll({
		isLoading: () => state.loading,
		setLoading: (loading) => (state.loading = loading),
		isDone: () => state.done,
		isOpen: () => state.open,
		restart: async () => {
			loadAll.reset();
			state.restarts += 1;
			state.offset = 0;
			state.done = false;
			await more();
		},
		loadMore: () => more()
	});
	async function more() {
		if (state.done || state.loading) return;
		state.loading = true;
		await Promise.resolve();
		state.loading = false;
		state.read.push(state.offset);
		state.offset += 100;
		if (state.offset >= pages * 100) state.done = true;
	}
	return { state, loadAll };
}

beforeEach(() => {
	vi.useFakeTimers();
});

afterEach(() => {
	vi.useRealTimers();
});

describe('load all members', () => {
	test('reads every page, a second apart, and is active only while it runs', async () => {
		const { state, loadAll } = list(3);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(0);
		expect(state.read).toEqual([0]);
		expect(loadAll.active).toBe(true);
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS - 1);
		expect(state.read).toEqual([0]);
		await vi.advanceTimersByTimeAsync(1);
		expect(state.read).toEqual([0, 100]);
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		await run;
		expect(state.read).toEqual([0, 100, 200]);
		expect(loadAll.active).toBe(false);
		expect(state.loading).toBe(false);
	});

	test('pause ends the loop at once and no further page is read', async () => {
		const { state, loadAll } = list(10);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		expect(state.read).toEqual([0, 100]);
		loadAll.stop();
		expect(loadAll.active).toBe(false);
		await run;
		expect(state.loading).toBe(false);
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS * 5);
		expect(state.read).toEqual([0, 100]);
	});

	test('pressing again after a pause goes on from the current offset', async () => {
		const { state, loadAll } = list(4);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		loadAll.stop();
		await run;
		const again = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS * 2);
		await again;
		expect(state.restarts).toBe(1);
		expect(state.read).toEqual([0, 100, 200, 300]);
		expect(loadAll.active).toBe(false);
	});

	test('restart starts from the first page even after a pause, as after a kick', async () => {
		const { state, loadAll } = list(10);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		loadAll.stop();
		await run;
		const again = loadAll.start({ restart: true });
		await vi.advanceTimersByTimeAsync(0);
		expect(state.restarts).toBe(2);
		expect(state.read).toEqual([0, 100, 0]);
		loadAll.stop();
		await again;
	});

	test('a list that starts over cancels a running load and leaves nothing to resume', async () => {
		const { state, loadAll } = list(10);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		// A sort or filter change: the list's own restart, which resets the load.
		loadAll.reset();
		await run;
		expect(loadAll.active).toBe(false);
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS * 3);
		expect(state.read).toEqual([0, 100]);
		const again = loadAll.start();
		await vi.advanceTimersByTimeAsync(0);
		expect(state.restarts).toBe(2);
		loadAll.stop();
		await again;
	});

	test('a cancel during the wait between pages frees the list at once, so its own reload is not turned away', async () => {
		const { state, loadAll } = list(3);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(0);
		expect(state.loading).toBe(true);
		loadAll.reset();
		expect(state.loading).toBe(false);
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		await run;
		expect(state.read).toEqual([0]);
		expect(state.loading).toBe(false);
	});

	test('a finished list loads from the start again, paused before or not', async () => {
		const { state, loadAll } = list(2);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		await run;
		expect(state.done).toBe(true);
		const again = loadAll.start();
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		await again;
		expect(state.restarts).toBe(2);
		expect(state.read).toEqual([0, 100, 0, 100]);
	});

	test('pause does nothing when no load runs, and a start while a page loads is ignored', async () => {
		const { state, loadAll } = list(3);
		loadAll.stop();
		state.loading = true;
		await loadAll.start();
		expect(state.restarts).toBe(0);
		expect(loadAll.active).toBe(false);
	});

	test('the loop ends when the list leaves the screen', async () => {
		const { state, loadAll } = list(10);
		const run = loadAll.start();
		await vi.advanceTimersByTimeAsync(0);
		state.open = false;
		await vi.advanceTimersByTimeAsync(LOAD_ALL_DELAY_MS);
		await run;
		expect(state.read).toEqual([0, 100]);
		expect(loadAll.active).toBe(false);
	});
});
