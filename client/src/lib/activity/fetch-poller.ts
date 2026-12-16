// Follows a server-side job the page started (the mutual friends fetch) until it stops running.

export class FetchPoller<T> {
	private timer: ReturnType<typeof setTimeout> | null = null;
	/** Why the last read failed, if it did. */
	lastError: unknown = null;

	/**
	 * `read` asks the server for the job's status; `running` says from what the page holds (which
	 * is also set when the job is started or the page loads) whether to keep going.
	 */
	constructor(
		private readonly read: () => Promise<T>,
		private readonly running: () => boolean,
		private readonly intervalMs = 1500
	) {}

	get polling(): boolean {
		return this.timer !== null;
	}

	/**
	 * Reads the status every interval while the job runs, calling `onStatus` with each, then
	 * `onFinished` once it has stopped. Starting while already polling does nothing. A read that
	 * fails is kept in `lastError` and tried again next time, as the job itself is still going.
	 */
	start(onStatus: (status: T) => void, onFinished: () => Promise<void> | void): void {
		if (this.timer) return;
		const poll = async () => {
			try {
				const next = await this.read();
				this.lastError = null;
				onStatus(next);
			} catch (error) {
				this.lastError = error;
			}
			if (this.running()) {
				this.timer = setTimeout(poll, this.intervalMs);
			} else {
				this.timer = null;
				await onFinished();
			}
		};
		this.timer = setTimeout(poll, this.intervalMs);
	}

	/** For a page that is going away. */
	stop(): void {
		if (this.timer) clearTimeout(this.timer);
		this.timer = null;
	}
}
