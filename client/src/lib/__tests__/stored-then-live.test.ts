import { describe, expect, test } from 'vitest';
import { showStoredThenLive, whenCurrent } from '../api/stored-then-live';

/** A read that answers when the test says so. */
function pending<T>() {
	let answer: (value: T) => void = () => {};
	let fail: (error: Error) => void = () => {};
	const promise = new Promise<T>((resolve, reject) => {
		answer = resolve;
		fail = reject;
	});
	return { promise, answer, fail };
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

/** What a dialog shows, and the order it was shown in. */
function dialog(current = () => true) {
	const shown: string[] = [];
	return {
		shown,
		isCurrent: current,
		showStored: (stored: string | undefined) => {
			if (!stored) return false;
			shown.push(`stored:${stored}`);
			return true;
		},
		showLive: (live: string | null) => {
			if (!live) return false;
			shown.push(`live:${live}`);
			return true;
		}
	};
}

// The world, avatar and user dialogs show the stored copy as soon as the server has read it, and
// VRChat's answer when it comes, instead of waiting for VRChat before showing anything.
describe('showStoredThenLive', () => {
	test('shows the stored copy before VRChat answers, then the live one', async () => {
		const stored = pending<string | undefined>();
		const live = pending<string | null>();
		const view = dialog();
		const done = showStoredThenLive({ stored: stored.promise, live: live.promise, ...view });
		stored.answer('row');
		await tick();
		expect(view.shown).toEqual(['stored:row']);
		live.answer('vrchat');
		await expect(done).resolves.toBe(true);
		expect(view.shown).toEqual(['stored:row', 'live:vrchat']);
	});

	test('does not show the stored copy over a live one that came first', async () => {
		const stored = pending<string | undefined>();
		const view = dialog();
		const done = showStoredThenLive({ stored: stored.promise, live: Promise.resolve('vrchat'), ...view });
		await tick();
		stored.answer('row');
		await expect(done).resolves.toBe(true);
		expect(view.shown).toEqual(['live:vrchat']);
	});

	test('keeps the stored copy when VRChat has nothing', async () => {
		const view = dialog();
		await expect(showStoredThenLive({ stored: Promise.resolve('row'), live: Promise.resolve(null), ...view })).resolves.toBe(true);
		expect(view.shown).toEqual(['stored:row']);
	});

	test('says nothing was shown when neither has it', async () => {
		const view = dialog();
		await expect(showStoredThenLive({ stored: Promise.resolve(undefined), live: Promise.resolve(null), ...view })).resolves.toBe(false);
		expect(view.shown).toEqual([]);
	});

	test("the stored read's failure is the dialog's only when VRChat's answer did not stand in", async () => {
		const failing = () => Promise.reject(new Error('server down'));
		await expect(showStoredThenLive({ stored: failing(), live: Promise.resolve(null), ...dialog() })).rejects.toThrow('server down');
		const view = dialog();
		await expect(showStoredThenLive({ stored: failing(), live: Promise.resolve('vrchat'), ...view })).resolves.toBe(true);
		expect(view.shown).toEqual(['live:vrchat']);
	});

	test('a stub is not shown first, only when VRChat shows nothing', async () => {
		const isStub = (stored: string | undefined) => stored === 'stub';
		const live = pending<string | null>();
		const view = dialog();
		const done = showStoredThenLive({ stored: Promise.resolve('stub'), live: live.promise, isStub, ...view });
		await tick();
		expect(view.shown).toEqual([]);
		live.answer('vrchat');
		await done;
		expect(view.shown).toEqual(['live:vrchat']);

		const hidden = dialog();
		await expect(showStoredThenLive({ stored: Promise.resolve('stub'), live: Promise.resolve(null), isStub, ...hidden })).resolves.toBe(true);
		expect(hidden.shown).toEqual(['stored:stub']);
	});

	test('shows nothing once another item was opened', async () => {
		let open = true;
		const live = pending<string | null>();
		const view = dialog(() => open);
		const done = showStoredThenLive({ stored: Promise.resolve('row'), live: live.promise, ...view });
		await tick();
		open = false;
		live.answer('vrchat');
		await done;
		expect(view.shown).toEqual(['stored:row']);
	});
});

describe('whenCurrent', () => {
	test('hands the answer over while the item is still open, and drops it after', async () => {
		const got: number[] = [];
		await whenCurrent(Promise.resolve(1), () => true, (n) => got.push(n));
		await whenCurrent(Promise.resolve(2), () => false, (n) => got.push(n));
		expect(got).toEqual([1]);
	});

	test('passes a failure on to the caller', async () => {
		await expect(whenCurrent(Promise.reject(new Error('no')), () => true, () => {})).rejects.toThrow('no');
	});
});
