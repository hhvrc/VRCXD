import { RingBuffer, slowRequest, type SlowRequest } from './request-timing';

// The last slow requests to the server since the page was opened, for Settings > Advanced >
// Diagnostics. Kept in memory only: a reload starts empty, and nothing leaves the browser.

class SlowRequests {
	#ring = new RingBuffer<SlowRequest>(20);
	items = $state<readonly SlowRequest[]>([]);

	/** One finished request; kept only when it was slow. */
	note(method: string, path: string, status: number, ms: number, serverTiming: string | null): void {
		const entry = slowRequest(method, path, status, ms, serverTiming);
		if (!entry) return;
		this.#ring.push(entry);
		this.items = this.#ring.items;
	}

	clear(): void {
		this.#ring.clear();
		this.items = this.#ring.items;
	}
}

export const slowRequests = new SlowRequests();
