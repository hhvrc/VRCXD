import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { FetchPoller } from '../activity/fetch-poller';

describe('FetchPoller', () => {
	beforeEach(() => vi.useFakeTimers());
	afterEach(() => vi.useRealTimers());

	function job(answers: (number | Error)[]) {
		let at = 0;
		let processed = 0;
		const finished = vi.fn();
		const seen: number[] = [];
		const poller = new FetchPoller<number>(
			async () => {
				const answer = answers[Math.min(at++, answers.length - 1)];
				if (answer instanceof Error) throw answer;
				return answer;
			},
			() => processed < 3,
			1500
		);
		poller.start((n) => { processed = n; seen.push(n); }, finished);
		return { poller, finished, seen };
	}

	test('reads every interval while the job runs, then says it finished once', async () => {
		const { poller, finished, seen } = job([1, 2, 3]);
		// the page starts a job it already knows is running
		await vi.advanceTimersByTimeAsync(1499);
		expect(seen).toEqual([]);
		await vi.advanceTimersByTimeAsync(1);
		expect(seen).toEqual([1]);
		await vi.advanceTimersByTimeAsync(3000);

		expect(seen).toEqual([1, 2, 3]);
		expect(finished).toHaveBeenCalledTimes(1);
		expect(poller.polling).toBe(false);
	});

	test('a read that fails is kept and tried again next time', async () => {
		const { poller, finished, seen } = job([new Error('offline'), 3]);

		await vi.advanceTimersByTimeAsync(1500);
		expect(poller.lastError).toEqual(new Error('offline'));
		expect(poller.polling).toBe(true);
		await vi.advanceTimersByTimeAsync(1500);

		expect(seen).toEqual([3]);
		expect(poller.lastError).toBeNull();
		expect(finished).toHaveBeenCalledTimes(1);
	});

	test('starting twice polls once, and stop ends it', async () => {
		let reads = 0;
		const poller = new FetchPoller<number>(async () => ++reads, () => true, 1000);
		poller.start(() => {}, () => {});
		poller.start(() => {}, () => {});

		await vi.advanceTimersByTimeAsync(1000);
		expect(reads).toBe(1);
		poller.stop();
		await vi.advanceTimersByTimeAsync(5000);

		expect(reads).toBe(1);
		expect(poller.polling).toBe(false);
	});
});

