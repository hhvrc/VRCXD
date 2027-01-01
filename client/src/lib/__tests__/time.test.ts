import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { sleep, withTimeout } from '#lib/helpers/time.js';

describe('time helpers', () => {
	beforeEach(() => vi.useFakeTimers());
	afterEach(() => vi.useRealTimers());

	test('sleep resolves only once the time has passed', async () => {
		let done = false;
		void sleep(500).then(() => (done = true));
		await vi.advanceTimersByTimeAsync(499);
		expect(done).toBe(false);
		await vi.advanceTimersByTimeAsync(1);
		expect(done).toBe(true);
	});

	test('withTimeout gives the answer when it comes in time and clears its timer', async () => {
		const answer = withTimeout(sleep(100).then(() => 'ok'), 1000, 'too slow');
		await vi.advanceTimersByTimeAsync(100);
		await expect(answer).resolves.toBe('ok');
		expect(vi.getTimerCount()).toBe(0);
	});

	test('withTimeout rejects with the message when the work is too slow', async () => {
		const answer = withTimeout(sleep(5000), 1000, 'too slow');
		const caught = answer.catch((e: Error) => e.message);
		await vi.advanceTimersByTimeAsync(1000);
		await expect(caught).resolves.toBe('too slow');
	});

	test('withTimeout passes the work\'s own failure on', async () => {
		await expect(withTimeout(Promise.reject(new Error('boom')), 1000, 'too slow')).rejects.toThrow('boom');
	});
});
