import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';
import { LUCIDE_FOR_REMIX } from '../icons/remix-icons';

// The app's own icons are drawn with lucide; the Remix Icon font is loaded only for a name a user
// stored or pasted that this table does not know. So every `ri-` name the source itself uses must be
// in the table, or the font would load for the app's own navigation.

const root = fileURLToPath(new URL('../../', import.meta.url));

function sources(dir: string): string[] {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name);
		if (entry.isDirectory()) return ['paraglide', 'gen', '__tests__', 'localization'].includes(entry.name) ? [] : sources(path);
		return /\.(svelte|ts)$/.test(entry.name) && !entry.name.endsWith('.d.ts') && entry.name !== 'remix-icons.ts' ? [path] : [];
	});
}

describe('Remix icon names', () => {
	test('every name the source uses is drawn with lucide', () => {
		const used = new Set<string>();
		for (const file of sources(root)) for (const match of readFileSync(file, 'utf-8').matchAll(/\bri-[a-z0-9]+(?:-[a-z0-9]+)*-(?:line|fill)\b/g)) used.add(match[0]);

		expect(used.size).toBeGreaterThan(40);
		expect([...used].filter((name) => !(name in LUCIDE_FOR_REMIX)).sort()).toEqual([]);
	});

	test('the table holds only names of the font, and every icon is a component', () => {
		for (const [name, icon] of Object.entries(LUCIDE_FOR_REMIX)) {
			expect(name).toMatch(/^ri-[a-z0-9-]+-(line|fill)$/);
			expect(icon).toBeTruthy();
		}
	});
});
