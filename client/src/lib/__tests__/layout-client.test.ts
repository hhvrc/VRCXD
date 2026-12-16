import { describe, expect, test } from 'vitest';
import { LayoutClient, type LayoutWorker } from '../activity/layout-client';

class FakeWorker implements LayoutWorker {
	posted: { requestId: number; [key: string]: unknown }[] = [];
	terminated = false;
	private message: ((e: { data: { requestId: number; positions?: Record<string, { x: number; y: number }>; error?: string } }) => void) | undefined;
	private error: ((e: { message: string }) => void) | undefined;

	postMessage(message: unknown) {
		this.posted.push(message as { requestId: number });
	}
	addEventListener(type: string, listener: unknown) {
		if (type === 'message') this.message = listener as typeof this.message;
		else this.error = listener as typeof this.error;
	}
	terminate() {
		this.terminated = true;
	}
	answer(requestId: number, positions: Record<string, { x: number; y: number }>) {
		this.message?.({ data: { requestId, positions } });
	}
	refuse(requestId: number, error: string) {
		this.message?.({ data: { requestId, error } });
	}
	crash(message: string) {
		this.error?.({ message });
	}
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

function client() {
	const worker = new FakeWorker();
	let created = 0;
	return { worker, layout: new LayoutClient(() => (created++, worker)), created: () => created };
}

describe('LayoutClient', () => {
	test('starts the worker on the first request only, and sends the request with its id', async () => {
		const { worker, layout, created } = client();
		expect(created()).toBe(0);

		const first = layout.run({ nodes: [1] });
		await tick();
		worker.answer(1, { a: { x: 1, y: 2 } });

		await expect(first).resolves.toEqual({ a: { x: 1, y: 2 } });
		expect(worker.posted).toEqual([{ requestId: 1, nodes: [1] }]);
		const second = layout.run({});
		await tick();
		worker.answer(2, {});
		await second;
		expect(created()).toBe(1);
	});

	test('sends the next request only after the one before is answered', async () => {
		const { worker, layout } = client();

		const first = layout.run({ n: 1 });
		const second = layout.run({ n: 2 });
		await tick();
		expect(worker.posted.map((p) => p.n)).toEqual([1]);

		worker.answer(1, {});
		await first;
		await tick();
		expect(worker.posted.map((p) => p.n)).toEqual([1, 2]);
		worker.answer(2, { b: { x: 0, y: 0 } });
		await expect(second).resolves.toEqual({ b: { x: 0, y: 0 } });
	});

	test('a worker that refuses one request fails it and goes on with the next', async () => {
		const { worker, layout } = client();

		const first = layout.run({ n: 1 });
		const second = layout.run({ n: 2 });
		await tick();
		worker.refuse(1, 'bad graph');
		await expect(first).rejects.toThrow('bad graph');
		await tick();
		worker.answer(2, {});

		await expect(second).resolves.toEqual({});
	});

	test('a crashed worker fails the request waiting for it', async () => {
		const { worker, layout } = client();

		const waiting = layout.run({});
		await tick();
		worker.crash('script error');

		await expect(waiting).rejects.toThrow('script error');
	});

	test('dispose fails what waits, stops the worker, and a later request starts a new one', async () => {
		const { worker, layout, created } = client();
		const waiting = layout.run({});
		await tick();

		layout.dispose();

		await expect(waiting).rejects.toThrow('Component unmounted');
		expect(worker.terminated).toBe(true);
		const again = layout.run({});
		await tick();
		expect(created()).toBe(2);
		worker.answer(2, {});
		await again;
	});
});
