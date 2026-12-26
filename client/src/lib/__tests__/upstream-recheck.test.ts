import { afterEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';

import { appearance } from '../settings/appearance.svelte.js';
import { dashboards } from '../nav/dashboards.svelte.js';
import { Toaster } from '../components/ui/sonner/index.js';

// Faults found while rechecking the ledger's exclusions (docs/prepush-coverage.md).

// The library's toaster, for the theme it is given: it draws no toast in a server render.
const themes = vi.hoisted(() => [] as unknown[]);
vi.mock('svelte-sonner', async (original) => ({
	...(await original<typeof import('svelte-sonner')>()),
	Toaster: (_renderer: unknown, props: { theme?: string }) => void themes.push(props.theme)
}));

afterEach(() => vi.unstubAllGlobals());

// A notification in a dark theme had dark text. The library colours a toast's second line by the
// toaster's own theme, not by the page's.
describe('upstream #1634 a notification is readable in the theme picked here', () => {
	test('the toaster follows a dark theme picked on a light system', () => {
		appearance.themeMode.value = 'dark';
		try {
			// Reading the body is what renders it.
			void render(Toaster, { props: {} }).body;
			expect(themes).toEqual(['dark']);
		} finally {
			appearance.themeMode.value = 'system';
		}
	});
});

// The server's README has people open http://<server>:5280, where a browser has no crypto.randomUUID.
test('a dashboard can be made on a page served over plain HTTP', () => {
	vi.stubGlobal('crypto', { getRandomValues: crypto.getRandomValues.bind(crypto) });
	expect(dashboards.create('Mine').id).not.toBe('');
});

test('upstream #1131 a wide upload fits the browser image limit before square padding', async () => {
	const { fitImage } = await import('../content/image-upload.js');
	const drawImage = vi.fn();
	vi.stubGlobal('Image', class {
		naturalWidth = 4000;
		naturalHeight = 2000;
		onload!: () => void;
		set src(_value: string) { queueMicrotask(() => this.onload()); }
	});
	vi.stubGlobal('document', {
		createElement: () => ({
			getContext: () => ({ drawImage }),
			toBlob: (done: (blob: Blob) => void, type: string) => done(new Blob([], { type }))
		})
	});
	expect((await fitImage(new Blob(), true)).type).toBe('image/png');
	expect(drawImage.mock.calls.map((call) => call.slice(1))).toEqual([[0, 0, 2000, 1000], [0, 500, 2000, 1000]]);
});
