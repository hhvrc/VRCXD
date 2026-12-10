/**
 * A pop-up that shows a stored copy and VRChat's live answer (the world, avatar and user dialogs)
 * asks for both at once and shows whichever is there first: the stored row, read from the
 * server's database, is nearly always first and is shown at once; the live answer replaces it
 * when it comes. A stored copy that comes after the live answer was shown is not shown over it.
 *
 * As the original's showWorldDialog, which fills each part of the dialog (visit count, last visit,
 * memo, the world) when its own read answers, nothing waits for a read it does not need.
 *
 * A stored row that is only a stub (known by its id, never read from VRChat) says nothing worth
 * showing first: it is shown only when VRChat's answer shows nothing, as it was before.
 *
 * `showStored` and `showLive` say whether they showed something. Nothing is shown once
 * `isCurrent()` is false (another item was opened meanwhile). Resolves to whether anything was
 * shown; the stored read's failure is thrown only when nothing was, since the live answer stands
 * in for it otherwise. The live read is expected to resolve (to null when VRChat has nothing).
 */
export async function showStoredThenLive<S, L>(options: {
	stored: Promise<S>;
	live: Promise<L>;
	isCurrent: () => boolean;
	showStored: (stored: S) => boolean;
	showLive: (live: L) => boolean;
	isStub?: (stored: S) => boolean;
}): Promise<boolean> {
	let liveShown = false;
	let shown = false;
	let stub: { value: S } | undefined;
	const storedDone = options.stored.then((stored) => {
		if (liveShown || !options.isCurrent()) return;
		if (options.isStub?.(stored)) {
			stub = { value: stored };
			return;
		}
		if (options.showStored(stored)) shown = true;
	});
	const liveDone = options.live.then((live) => {
		if (!options.isCurrent()) return;
		if (options.showLive(live)) liveShown = shown = true;
	});
	const [storedResult, liveResult] = await Promise.allSettled([storedDone, liveDone]);
	if (liveResult.status === 'rejected') throw liveResult.reason;
	if (storedResult.status === 'rejected' && !shown) throw storedResult.reason;
	if (!shown && stub && options.isCurrent() && options.showStored(stub.value)) shown = true;
	return shown;
}

/** Hands an answer over when it comes, unless another item was opened meanwhile. */
export function whenCurrent<T>(read: Promise<T>, isCurrent: () => boolean, show: (value: T) => void): Promise<void> {
	return read.then((value) => {
		if (isCurrent()) show(value);
	});
}
