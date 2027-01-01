import { describe, expect, test } from 'vitest';
import { bundleFolder } from '../agent/bundle-cache.svelte.js';

// The cache row's folder button: the agent reports the bundle's folder as the PC writes paths, and
// opens only a path that is relative to VRChat's cache folder.
describe("a cached bundle's folder", () => {
	test('a Windows path gives the asset id and version, not the whole path', () => {
		expect(bundleFolder('C:\\Users\\me\\AppData\\LocalLow\\VRChat\\VRChat\\Cache-WindowsPlayer\\0123456789ABCDEF\\000000000000000000000000ab010000')).toBe(
			'0123456789ABCDEF/000000000000000000000000ab010000'
		);
	});

	test('a Linux path gives the same', () => {
		expect(bundleFolder('/home/me/.steam/compatdata/438100/pfx/Cache-WindowsPlayer/0123456789ABCDEF/000000000000000000000000ab010000')).toBe(
			'0123456789ABCDEF/000000000000000000000000ab010000'
		);
	});

	test('no path gives none', () => {
		expect(bundleFolder('')).toBe('');
	});
});
