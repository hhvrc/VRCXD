// The favorites page's two slow walks over a group, each one request at a time with a pause, so a
// big group does not hit VRChat all at once.

import { sleep } from '#lib/helpers/time.js';

/**
 * Goes through items one at a time, `delayMs` apart, until done or cancelled. Cancelling ends the
 * pause at once, so a stop is felt now and not up to a second later.
 */
export class PacedRun {
	cancelled = false;
	private wake: (() => void) | undefined;

	/** The original's local Refresh: step, wait, step, wait; no wait after the last. */
	async each<T>(items: T[], step: (item: T) => Promise<unknown>, delayMs: number): Promise<void> {
		for (const item of items) {
			if (this.cancelled) return;
			await step(item);
			if (this.cancelled) return;
			await new Promise<void>((resolve) => {
				const timer = setTimeout(resolve, delayMs);
				this.wake = () => {
					clearTimeout(timer);
					resolve();
				};
			});
		}
	}

	cancel(): void {
		this.cancelled = true;
		this.wake?.();
	}
}

/**
 * The original's checkInvalidLocalAvatars: asks, for each id, whether it still exists, and gives
 * back the ones that do not. Only a found one is followed by a pause, as the original has it: a
 * missing answer is quick.
 */
export async function findMissing(
	ids: string[],
	exists: (id: string) => Promise<boolean>,
	onProgress: (current: number, total: number) => void,
	pauseMs = 500,
	wait: (ms: number) => Promise<void> = sleep
): Promise<string[]> {
	const missing: string[] = [];
	for (const [i, id] of ids.entries()) {
		onProgress(i + 1, ids.length);
		if (!(await exists(id))) missing.push(id);
		else await wait(pauseMs);
	}
	return missing;
}
