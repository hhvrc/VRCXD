/**
 * Reads that are made once per key (an account, an account and a kind) and kept: the first ask
 * starts the read, later asks find it started. A read that fails is forgotten, so the next ask
 * tries again.
 */
export class LoadOnce {
	#started = new Set<string>();

	start(key: string, load: () => Promise<unknown>) {
		if (this.#started.has(key)) return;
		this.#started.add(key);
		load().then(undefined, () => this.#started.delete(key));
	}
}
