// The original's "load all members" with its Pause (loadAllGroupMembers, loadRemainingGroupMembers,
// cancelLoadAllGroupMembers and stopLoadAllGroupMembers, which useGroupMembers and
// useGroupModerationData each carry a copy of). The group pop-up's Members tab and the moderation
// tool's share this one: a page a second until the list is done, a pause that keeps the offset, and
// a cancel for whatever starts the list over.

export type MemberLoadAllHost = {
	/** A page or the list's start is being read. */
	isLoading: () => boolean;
	setLoading: (loading: boolean) => void;
	/** The last page has been read. */
	isDone: () => boolean;
	/** The list is still on screen; the loop ends when it goes. */
	isOpen: () => boolean;
	/** Starts the list over from its first page. It calls reset(), as the original's getGroupMembers does. */
	restart: () => Promise<unknown>;
	loadMore: () => Promise<unknown>;
};

/** The original waits a second between pages. */
export const LOAD_ALL_DELAY_MS = 1000;

export class MemberLoadAll {
	/** The loop is running: the refresh button is a Pause. */
	active = $state(false);
	#stopped = false;
	#run = 0;
	#skipDelay: (() => void) | undefined;
	/** The loop is in its wait between pages, holding the host's loading flag. */
	#waiting = false;
	#host: MemberLoadAllHost;

	constructor(host: MemberLoadAllHost) {
		this.#host = host;
	}

	/** Continues from the current offset if a previous load was paused part way; `restart` starts over regardless. */
	async start(options: { restart?: boolean } = {}) {
		if (this.#host.isLoading()) return;
		if (options.restart || !this.#stopped || this.#host.isDone()) await this.#host.restart();
		await this.#loadRemaining();
	}

	async #loadRemaining() {
		const run = ++this.#run;
		this.#stopped = false;
		this.active = true;
		try {
			while (run === this.#run && this.#host.isOpen() && !this.#host.isDone()) {
				this.#host.setLoading(true);
				this.#waiting = true;
				await new Promise<void>((resolve) => {
					this.#skipDelay = resolve;
					setTimeout(resolve, LOAD_ALL_DELAY_MS);
				});
				// A cancel during the wait has already cleared the host's flag, and whatever the host
				// started since owns it now.
				if (run !== this.#run) return;
				this.#waiting = false;
				this.#host.setLoading(false);
				if (run !== this.#run) return;
				await this.#host.loadMore();
			}
		} finally {
			if (run === this.#run) this.active = false;
		}
	}

	#cancel() {
		this.#run++;
		this.active = false;
		// The wait between pages holds the host's loading flag. It is cleared here and not when the
		// wait resumes, so a host that starts its own load right after a cancel is not turned away.
		if (this.#waiting) {
			this.#waiting = false;
			this.#host.setLoading(false);
		}
		this.#skipDelay?.();
		this.#skipDelay = undefined;
	}

	/** Pause: the loop ends, and the next start goes on from where it was. */
	stop() {
		if (!this.active) return;
		this.#cancel();
		this.#stopped = true;
	}

	/** The list starts over (a sort, a filter, another group): a running load ends and nothing is left to resume. */
	reset() {
		this.#cancel();
		this.#stopped = false;
	}
}
