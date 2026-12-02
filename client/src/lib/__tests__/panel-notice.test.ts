import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { PanelNotice } from '../people/panel-notice.svelte.js';

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe("the sidebar panels' notice", () => {
	test('shows a notice for three seconds', () => {
		const notice = new PanelNotice();
		notice.say('Status updated');

		vi.advanceTimersByTime(2999);
		expect(notice.text).toBe('Status updated');
		vi.advanceTimersByTime(1);
		expect(notice.text).toBe('');
	});

	test('a newer notice gets its own three seconds instead of being cleared by the older timer', () => {
		const notice = new PanelNotice();
		notice.say('first');
		vi.advanceTimersByTime(2000);
		notice.say('second');

		vi.advanceTimersByTime(1500);
		expect(notice.text).toBe('second');
		vi.advanceTimersByTime(1500);
		expect(notice.text).toBe('');
	});

	test('says what was done, or why it failed', async () => {
		const notice = new PanelNotice();
		await notice.act(async () => {}, 'Invite sent');
		expect(notice.text).toBe('Invite sent');

		await notice.act(async () => {
			throw new Error('Not allowed');
		}, 'Invite sent');
		expect(notice.text).toBe('Not allowed');
	});
});
