import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), warning: vi.fn(() => 'progress'), dismiss: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const { copyOrSayFailed, copyText, runBatch } = await import('../helpers/feedback.js');

const clipboard = (writeText: (text: string) => Promise<void>) => vi.stubGlobal('navigator', { clipboard: { writeText } });

// The original's copyToClipboard, which the game log's Copy items and a location's Share use:
// "Copied successfully!" or the caller's own words, and "Copy failed" when the clipboard refuses.
describe('copying to the clipboard', () => {
	beforeEach(() => {
		toast.success.mockReset();
		toast.error.mockReset();
	});
	afterEach(() => vi.unstubAllGlobals());

	test('a copy says so, in the words it is given or the original\'s own', async () => {
		const written: string[] = [];
		clipboard(async (text) => void written.push(text));

		expect(await copyText('https://example.com/video')).toBe(true);
		expect(await copyText('https://vrchat.com/home/world/wrld_1', 'World URL copied to clipboard')).toBe(true);

		expect(written).toEqual(['https://example.com/video', 'https://vrchat.com/home/world/wrld_1']);
		expect(toast.success.mock.calls).toEqual([['Copied successfully!'], ['World URL copied to clipboard']]);
		expect(toast.error).not.toHaveBeenCalled();
	});

	test('a refused clipboard is said once, as a failure', async () => {
		clipboard(() => Promise.reject(new DOMException('Write permission denied.', 'NotAllowedError')));

		expect(await copyText('text')).toBe(false);

		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledTimes(1);
		expect(toast.error).toHaveBeenCalledWith('Copy failed');
	});

	test('a browser with no clipboard, as on a page not served over https, fails the same way', async () => {
		vi.stubGlobal('navigator', {});

		expect(await copyText('text')).toBe(false);
		expect(await copyOrSayFailed('text')).toBe(false);

		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error.mock.calls).toEqual([['Copy failed'], ['Copy failed']]);
	});

	// The calendar event card: the page that shows it says "copied", so the copy itself stays quiet.
	test('a caller that reports the copy itself hears whether it happened, and only a failure is said here', async () => {
		clipboard(async () => {});
		expect(await copyOrSayFailed('text')).toBe(true);
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).not.toHaveBeenCalled();

		clipboard(() => Promise.reject(new Error('denied')));
		expect(await copyOrSayFailed('text')).toBe(false);
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledTimes(1);
	});
});

// The original's batch metadata removal and print cropping: a warning while it runs, then the outcome.
describe('a batch job on the PC', () => {
	beforeEach(() => {
		for (const fn of Object.values(toast)) fn.mockClear();
	});

	test('says it is running, then that it is complete', async () => {
		await runBatch('Batch print cropping', async () => {});

		expect(toast.warning).toHaveBeenCalledWith('Batch print cropping in progress...', { duration: Infinity, position: 'bottom-right' });
		expect(toast.success).toHaveBeenCalledWith('Batch print cropping complete');
		expect(toast.dismiss).toHaveBeenCalledWith('progress');
	});

	test('says why it failed, and takes the running warning away', async () => {
		await runBatch('Batch metadata removal', async () => {
			throw new Error('The agent is not connected');
		});

		expect(toast.error).toHaveBeenCalledWith('Batch metadata removal failed: The agent is not connected');
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.dismiss).toHaveBeenCalledWith('progress');
	});
});
