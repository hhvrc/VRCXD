import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
vi.mock('#lib/api/client.js', async () => ({
	api: { get: (...args: unknown[]) => get(...args), post: () => Promise.resolve() },
	accountPath: (await import('./helpers/mocks.js')).accountPath
}));
type LiveListener = (event: { event: { case: string; value: unknown } }) => void;
const live = vi.hoisted(() => ({ listeners: [] as LiveListener[], reconnect: () => {} }));
vi.mock('#lib/api/live.svelte.js', () => ({
	onReconnect: (listener: () => void) => (live.reconnect = listener),
	onLiveEvent: (listener: LiveListener) => {
		live.listeners.push(listener);
		return () => {};
	}
}));

const { customTag } = await import('../people/custom-tags.svelte.js');

// The account's custom tags are read once per account on first use and then kept current by the
// live CustomTagChanged; a read that failed is tried again on the next use.
const TAGS = (account: string) => `/1/accounts/${account}/custom-tags`;
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(() => {
	get.mockReset();
	vi.spyOn(console, 'error').mockImplementation(() => {});
});

describe('customTag', () => {
	test('reads the account once and answers from it after', async () => {
		get.mockResolvedValue([{ userId: 'usr_a', tag: 'Friend', colour: '#ff0000' }]);
		expect(customTag('usr_once', 'usr_a')).toBeUndefined();
		expect(customTag('usr_once', 'usr_b')).toBeUndefined();
		await settle();
		expect(customTag('usr_once', 'usr_a')).toEqual({ tag: 'Friend', colour: '#ff0000' });
		expect(customTag('usr_once', 'usr_b')).toBeUndefined();
		expect(get.mock.calls.map((c) => c[0])).toEqual([TAGS('usr_once')]);
	});

	test('a failed read is tried again on the next use', async () => {
		get.mockRejectedValueOnce(new Error('down'));
		expect(customTag('usr_retry', 'usr_a')).toBeUndefined();
		await settle();
		expect(console.error).toHaveBeenCalled();
		get.mockResolvedValueOnce([{ userId: 'usr_a', tag: 'Back' }]);
		expect(customTag('usr_retry', 'usr_a')).toBeUndefined();
		await settle();
		expect(customTag('usr_retry', 'usr_a')).toEqual({ tag: 'Back', colour: '' });
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('a live change lands in a read account and waits for the read of one not read yet', async () => {
		get.mockResolvedValue([]);
		customTag('usr_live', 'usr_a');
		await settle();
		live.listeners.forEach((l) => l({ event: { case: 'customTag', value: { accountId: 'usr_live', userId: 'usr_a', tag: 'New', colour: 'red', cleared: false } } }));
		expect(customTag('usr_live', 'usr_a')).toEqual({ tag: 'New', colour: 'red' });
		live.listeners.forEach((l) => l({ event: { case: 'customTag', value: { accountId: 'usr_unread', userId: 'usr_a', tag: 'New', colour: 'red', cleared: false } } }));
		expect(get).toHaveBeenCalledTimes(1);
	});
});

test('a reconnect replaces a pending read and keeps newer tag changes', async () => {
	const old = Promise.withResolvers<unknown>();
	const current = Promise.withResolvers<unknown>();
	get.mockImplementation((path) => path === TAGS('usr_gap') ? old.promise : Promise.resolve([]));
	customTag('usr_gap', 'usr_a');
	get.mockImplementation((path) => path === TAGS('usr_gap') ? current.promise : Promise.resolve([]));
	live.reconnect();
	live.listeners.forEach((l) => l({ event: { case: 'customTag', value: { accountId: 'usr_gap', userId: 'usr_a', tag: 'New', colour: '', cleared: false } } }));
	current.resolve([{ userId: 'usr_a', tag: 'Old' }, { userId: 'usr_b', tag: 'Missed' }]);
	await settle();
	old.resolve([]);
	await settle();
	expect(customTag('usr_gap', 'usr_a')?.tag).toBe('New');
	expect(customTag('usr_gap', 'usr_b')?.tag).toBe('Missed');
});
