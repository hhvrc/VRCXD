import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';

// Screen reader users heard "button" and nothing else for the buttons that show only an icon or a
// picture. Every one needs a name: an aria-label, a title, or whatever a spread of props gives it.
const src = fileURLToPath(new URL('../../', import.meta.url));

function components(directory: string): string[] {
	return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
		const path = join(directory, entry.name);
		// The ui folder holds the primitives, which are named by whoever uses them.
		if (entry.isDirectory()) return entry.name === 'ui' ? [] : components(path);
		return entry.name.endsWith('.svelte') ? [path] : [];
	});
}

/** The opening tags of an element, to the first `>` outside an expression, with where each ends. */
function openings(source: string, tag: string): { opening: string; end: number }[] {
	return [...source.matchAll(new RegExp(`<${tag}(?=[\\s/>])`, 'g'))].map((match) => {
		let end = match.index;
		for (let depth = 0; end < source.length; end++) {
			if (source[end] === '{') depth++;
			else if (source[end] === '}') depth--;
			else if (source[end] === '>' && depth === 0) break;
		}
		return { opening: source.slice(match.index, end + 1), end };
	});
}

const named = (opening: string) => /aria-label|aria-labelledby|title=|\{\.\.\./.test(opening);

const files = components(src).map((path) => ({ name: relative(src, path).replaceAll('\\', '/'), source: readFileSync(path, 'utf8') }));

describe('upstream #1785 #1815 icon-only controls have a name', () => {
	test('every icon-sized Button and every Toggle is named', () => {
		const icons = files.flatMap((file) =>
			openings(file.source, 'Button')
				.filter(({ opening }) => /size="icon/.test(opening))
				.map(({ opening }) => ({ file: file.name, opening }))
		);
		expect(icons.length).toBeGreaterThan(20);
		expect(icons.filter((button) => !named(button.opening))).toEqual([]);
		const toggles = files.flatMap((file) => openings(file.source, 'Toggle').map(({ opening }) => ({ file: file.name, opening })));
		expect(toggles.filter((toggle) => !named(toggle.opening))).toEqual([]);
	});

	test.skip('Bug: plain buttons holding only an icon or a picture have no name (feed row expander, notification sender, boop emojis and others)', () => {
		const unnamed = files.flatMap((file) =>
			openings(file.source, 'button')
				.filter(({ opening, end }) => {
					if (named(opening)) return false;
					const inner = file.source.slice(end + 1, file.source.indexOf('</button>', end));
					return !inner
						.replace(/<!--[\s\S]*?-->/g, '')
						.replace(/<[^>]*>/g, '')
						.replace(/\{[#/:@][^}]*\}/g, '')
						.trim();
				})
				.map(() => file.name)
		);
		expect(unnamed).toEqual([]);
	});
});
