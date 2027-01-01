import { describe, expect, test, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));

const store = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => store.get(key) ?? null,
	setItem: (key: string, value: string) => void store.set(key, value),
	removeItem: (key: string) => void store.delete(key)
});

/** The app as a page load has it: the modules read what the browser kept. */
async function load() {
	vi.resetModules();
	const { appearance } = await import('../settings/appearance.svelte.js');
	const { getLocale } = await import('../paraglide/runtime.js');
	return { appearance, getLocale };
}

// After an update the interface came up in English although another language had been picked.
describe('upstream #1408 the picked language', () => {
	test('is the one shown after the page is loaded again', async () => {
		const first = await load();
		expect(first.getLocale()).toBe('en');
		// Showing English before anything was picked must not count as a choice.
		expect(first.appearance.languagePicked).toBe(false);
		first.appearance.appLanguage.value = 'zh-CN';

		const second = await load();
		expect(second.getLocale()).toBe('zh-CN');
		expect(second.appearance.languagePicked).toBe(true);
	});
});
