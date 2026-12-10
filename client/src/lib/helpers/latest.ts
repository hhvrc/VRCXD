/**
 * Which of several overlapping requests is the one that counts: starting one makes every earlier
 * one stale, so a slower answer to an older search or period never replaces the newer one.
 */
export class Latest {
	#count = 0;

	/** Starts a request; the check it returns tells whether that request is still the latest. */
	start(): () => boolean {
		const mine = ++this.#count;
		return () => mine === this.#count;
	}

	/** The same check for the request under way now, for work that continues it rather than starting another. */
	current(): () => boolean {
		const mine = this.#count;
		return () => mine === this.#count;
	}

	/** Makes every request under way stale, as when the dialog closes or the input changes. */
	cancel(): void {
		this.#count++;
	}
}
