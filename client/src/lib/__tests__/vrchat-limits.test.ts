import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';

// The inputs' limits against the table the server's request bodies and status rules are held to as
// well (server/API.IntegrationTests/Tests/VrchatLimitsTableTests.cs). A limit changed here only lets
// the page offer what the server refuses, or refuse what VRChat takes.
const root = fileURLToPath(new URL('../../../', import.meta.url));
const tablePath = fileURLToPath(new URL('../../../../server/Common/Protos/vrchat-limits.json', import.meta.url));

type Site = { file: string; near: string; bound?: 'min' | 'max' } | { module: string; export: string; bound?: 'min' | 'max' };
type Limit = { name: string; kind: 'length' | 'count' | 'range'; min?: number; max: number; client: Site[] };
const table = JSON.parse(readFileSync(tablePath, 'utf8')) as { limits: Limit[] };

// Inputs whose limit is not a field of VRChat's or the server's: a hex colour, a Google API key and
// the webhook address, which the server checks as an address.
const notInTable = new Set(['src/lib/components/common/color-picker-button.svelte', 'src/lib/components/settings/integrations-tab.svelte', 'src/lib/components/settings/session-webhook.svelte']);

/** How far below the near text the limit may be, for an element written over several lines. */
const REACH = 6;
const maxlength = /maxlength=\{?"?(\d+|[A-Z_]+)"?\}?/;

const linesOf = (file: string) => readFileSync(join(root, file), 'utf8').split('\n');

/** The limit a line holds: a maxlength, a min and max, a length check or a slice. */
function read(line: string): { min?: number; max?: number } | null {
	const range = /min="(\d+)" max="(\d+)"/.exec(line);
	if (range) return { min: Number(range[1]), max: Number(range[2]) };
	const length = maxlength.exec(line);
	if (length && /^\d+$/.test(length[1])) return { max: Number(length[1]) };
	const atLeast = /length >= (\d+)/.exec(line) ?? /\.slice\(0, (\d+)\)/.exec(line);
	if (atLeast) return { max: Number(atLeast[1]) };
	return null;
}

/** Where a line site's limit is, as "file:line" (1-based), and what it holds. */
function find(site: { file: string; near: string }): { at: string; holds: { min?: number; max?: number } } {
	const lines = linesOf(site.file);
	const starts = lines.flatMap((l, i) => (l.includes(site.near) ? [i] : []));
	if (starts.length !== 1) throw new Error(`${site.file}: "${site.near}" is on ${starts.length} lines, not one`);
	for (let i = starts[0]; i < Math.min(lines.length, starts[0] + REACH + 1); i++) {
		const holds = read(lines[i]);
		if (holds) return { at: `${site.file}:${i + 1}`, holds };
	}
	throw new Error(`${site.file}: no limit at or below "${site.near}"`);
}

function svelteFiles(dir: string): string[] {
	return readdirSync(dir).flatMap((name) => {
		const path = join(dir, name);
		if (statSync(path).isDirectory()) return name === 'gen' || name === 'paraglide' ? [] : svelteFiles(path);
		return path.endsWith('.svelte') ? [relative(root, path).split(sep).join('/')] : [];
	});
}

describe('vrchat limits', () => {
	test('every input listed holds its limit from the table', async () => {
		const wrong: string[] = [];
		for (const limit of table.limits) {
			for (const site of limit.client) {
				const bound = site.bound ?? 'max';
				// A constant holds one end; an input with min and max holds both of a range.
				const both = limit.kind === 'range' && bound === 'max' && !('module' in site);
				const want = both ? `${limit.min}..${limit.max}` : `${bound === 'min' ? limit.min : limit.max}`;
				let got: string;
				let at: string;
				if ('module' in site) {
					const mod = (await import(/* @vite-ignore */ join(root, site.module))) as Record<string, unknown>;
					got = String(mod[site.export]);
					at = `${site.module} ${site.export}`;
				} else {
					const found = find(site);
					at = found.at;
					got = both ? `${found.holds.min}..${found.holds.max}` : `${found.holds.max}`;
				}
				if (got !== want) wrong.push(`${limit.name}: ${at} holds ${got}, the table says ${want}`);
			}
		}
		expect(wrong).toEqual([]);
	});

	// A maxlength added to an input is added to the table too, so the server's limit is held to it:
	// as a line of its own, or by a constant the table lists.
	test('every maxlength in a component is in the table', () => {
		const sites = table.limits.flatMap((l) => l.client);
		const listed = new Set(sites.flatMap((s) => ('file' in s ? [find(s).at] : [])));
		const constants = new Set(sites.flatMap((s) => ('module' in s ? [s.export] : [])));
		const unlisted = svelteFiles(join(root, 'src'))
			.filter((file) => !notInTable.has(file))
			.flatMap((file) =>
				linesOf(file).flatMap((line, i) => {
					const found = maxlength.exec(line);
					return found && !constants.has(found[1]) ? [`${file}:${i + 1}`] : [];
				})
			)
			.filter((at) => !listed.has(at));
		expect(unlisted).toEqual([]);
	});
});
