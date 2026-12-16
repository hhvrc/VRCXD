// The main-thread side of graph-layout.worker.ts (the original's graphLayoutWorker.js): requests
// go to the worker one at a time and each is answered by its request id, so two layouts asked for
// close together never run over one another or take each other's answer.

export type LayoutPositions = Record<string, { x: number; y: number }>;

/** The part of a Worker this needs, so a test can stand in for it. */
export type LayoutWorker = {
	postMessage(message: unknown): void;
	addEventListener(type: 'message', listener: (event: { data: { requestId: number; positions?: LayoutPositions; error?: string } }) => void): void;
	addEventListener(type: 'error', listener: (event: { message: string }) => void): void;
	terminate(): void;
};

type Pending = { resolve: (positions: LayoutPositions) => void; reject: (error: Error) => void };

export class LayoutClient {
	private worker: LayoutWorker | null = null;
	private nextId = 0;
	private readonly pending = new Map<number, Pending>();
	private queue: Promise<unknown> = Promise.resolve();

	/** `create` starts the worker the first time a layout is asked for. */
	constructor(private readonly create: () => LayoutWorker) {}

	/** Lays the graph out after every earlier request has finished; a failed one does not block the next. */
	run(request: Record<string, unknown>): Promise<LayoutPositions> {
		const id = ++this.nextId;
		const task = this.queue.then(
			() =>
				new Promise<LayoutPositions>((resolve, reject) => {
					this.pending.set(id, { resolve, reject });
					this.ensureWorker().postMessage({ requestId: id, ...request });
				})
		);
		// The caller gets this request's failure from `task`; the line behind it only waits its turn.
		this.queue = task.then(
			() => undefined,
			() => undefined
		);
		return task;
	}

	/** Fails what is waiting and stops the worker, for a page that is going away. */
	dispose(): void {
		this.failAll('Component unmounted');
		this.worker?.terminate();
		this.worker = null;
	}

	private ensureWorker(): LayoutWorker {
		if (this.worker) return this.worker;
		const worker = this.create();
		worker.addEventListener('message', (event) => {
			const { requestId, positions, error } = event.data;
			const waiting = this.pending.get(requestId);
			if (!waiting) return;
			this.pending.delete(requestId);
			if (error) waiting.reject(new Error(error));
			else waiting.resolve(positions ?? {});
		});
		worker.addEventListener('error', (event) => this.failAll(event.message));
		this.worker = worker;
		return worker;
	}

	private failAll(message: string): void {
		for (const [id, waiting] of this.pending) {
			waiting.reject(new Error(message));
			this.pending.delete(id);
		}
	}
}
