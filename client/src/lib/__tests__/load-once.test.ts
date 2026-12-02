import { describe, expect, test, vi } from 'vitest';
import { LoadOnce } from '../helpers/load-once.js';

describe('load once', () => {
	test('a key is read the first time it is asked for, not again', async () => {
		const once = new LoadOnce();
		const load = vi.fn(async () => 'done');
		once.start('usr_a', load);
		once.start('usr_a', load);
		await Promise.resolve();
		once.start('usr_a', load);
		expect(load).toHaveBeenCalledTimes(1);
	});

	test('each key is read on its own', () => {
		const once = new LoadOnce();
		const load = vi.fn(async () => 'done');
		once.start('usr_a', load);
		once.start('usr_b', load);
		expect(load).toHaveBeenCalledTimes(2);
	});

	test('a read that fails is asked again next time', async () => {
		const once = new LoadOnce();
		const load = vi.fn().mockRejectedValueOnce(new Error('offline')).mockResolvedValue('done');
		once.start('usr_a', load);
		once.start('usr_a', load);
		expect(load).toHaveBeenCalledTimes(1);
		await new Promise((resolve) => setTimeout(resolve, 0));
		once.start('usr_a', load);
		expect(load).toHaveBeenCalledTimes(2);
	});
});
