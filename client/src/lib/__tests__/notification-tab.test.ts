import { afterEach, expect, test, vi } from 'vitest';
import { listenInOneTab } from '../notifications/notification-tab.js';

afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers(); });

test('locks are scoped to an account and released on switch, even while queued', async () => {
	const queue = new Map<string, Promise<void>>();
	const request = vi.fn((name: string, _: unknown, callback: () => Promise<void>) => {
		const task = (queue.get(name) ?? Promise.resolve()).then(callback);
		queue.set(name, task);
		return task;
	});
	vi.stubGlobal('navigator', { locks: { request } });
	const active = new Set<string>();
	const open = (account: string, tab: string) => listenInOneTab(account, () => {
		active.add(tab);
		return () => active.delete(tab);
	});
	const first = open('a', 'one');
	const waiting = open('a', 'cancelled');
	const next = open('a', 'two');
	const other = open('b', 'three');
	await Promise.resolve();
	expect([...active]).toEqual(['one', 'three']);
	waiting();
	first();
	await vi.waitFor(() => expect([...active]).toEqual(['three', 'two']));
	next();
	other();
	await Promise.all(queue.values());
	expect(active.size).toBe(0);
});

test('without locks two tabs elect one listener and hand over when it closes', () => {
	vi.useFakeTimers();
	vi.stubGlobal('navigator', {});
	const channels = new Set<Channel>();
	class Channel {
		onmessage?: (event: { data: unknown }) => void;
		constructor() { channels.add(this); }
		postMessage(data: unknown) {
			for (const peer of channels) if (peer !== this) peer.onmessage?.({ data });
		}
		close() { channels.delete(this); }
	}
	vi.stubGlobal('BroadcastChannel', Channel);
	let count = 0;
	const open = () => listenInOneTab('a', () => { count++; return () => { count--; }; });
	const first = open();
	vi.advanceTimersByTime(200);
	const second = open();
	vi.advanceTimersByTime(200);
	expect(count).toBe(1);
	first();
	expect(count).toBe(1);
	second();
	expect(count).toBe(0);
});
