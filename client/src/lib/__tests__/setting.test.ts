import { beforeEach, describe, expect, test, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));

const store = new Map<string, string>();
vi.stubGlobal('localStorage', {
	getItem: (key: string) => store.get(key) ?? null,
	setItem: (key: string, value: string) => void store.set(key, value),
	removeItem: (key: string) => void store.delete(key)
});

const { Setting } = await import('../settings/setting.svelte.js');

describe('a per-browser setting', () => {
	beforeEach(() => store.clear());

	test('starts at the fallback when nothing is stored', () => {
		expect(new Setting('VRCX_flag', true).value).toBe(true);
	});

	test('reads what is stored and writes every change back', () => {
		store.set('VRCX_size', '50');
		const size = new Setting('VRCX_size', 20);
		expect(size.value).toBe(50);
		size.value = 100;
		expect(size.value).toBe(100);
		expect(store.get('VRCX_size')).toBe('100');
	});

	test('without a normalizer a stored value is taken as it is', () => {
		store.set('VRCX_flag', '"yes"');
		expect(new Setting<unknown>('VRCX_flag', false).value).toBe('yes');
	});

	test('a normalizer runs on read and on write', () => {
		const pick = (value: unknown): string => (value === 'b' ? 'b' : 'a');
		store.set('VRCX_pick', '"zzz"');
		const setting = new Setting('VRCX_pick', 'a', pick);
		expect(setting.value).toBe('a');
		setting.value = 'q';
		expect(store.get('VRCX_pick')).toBe('"a"');
		setting.value = 'b';
		expect(store.get('VRCX_pick')).toBe('"b"');
	});

	test('reload takes a change another tab stored', () => {
		const flag = new Setting('VRCX_flag', false);
		store.set('VRCX_flag', 'true');
		expect(flag.value).toBe(false);
		flag.reload();
		expect(flag.value).toBe(true);
	});
});
