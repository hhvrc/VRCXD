import { describe, expect, it } from 'vitest';
import { MetadataCache, nextSort, searchRows, sortRows, type SearchRow } from '../content/screenshot-search.js';

const enc = new TextEncoder();
function chunk(type: string, data: Uint8Array): Uint8Array {
	const out = new Uint8Array(12 + data.length);
	new DataView(out.buffer).setUint32(0, data.length);
	out.set(enc.encode(type), 4);
	out.set(data, 8);
	return out;
}
function png(description?: object): Uint8Array {
	const ihdr = new Uint8Array(13);
	new DataView(ihdr.buffer).setUint32(0, 640);
	new DataView(ihdr.buffer).setUint32(4, 480);
	const text = description ? [chunk('iTXt', new Uint8Array([...enc.encode('Description'), 0, 0, 0, 0, 0, ...enc.encode(JSON.stringify(description))]))] : [];
	const parts = [new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', ihdr), ...text, chunk('IDAT', new Uint8Array(4)), chunk('IEND', new Uint8Array())];
	const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
	let at = 0;
	for (const p of parts) (out.set(p, at), (at += p.length));
	return out;
}
const vrcx = (world: string, players: string[]) => ({
	application: 'VRCX',
	version: 1,
	author: { id: 'usr_a', displayName: 'Ann' },
	world: { id: 'wrld_1', name: world, instanceId: 'wrld_1:1' },
	players: players.map((name, i) => ({ id: `usr_${i}`, displayName: name }))
});
const file = (name: string, bytes: Uint8Array, lastModified = 1_700_000_000_000) => new File([bytes as BlobPart], name, { lastModified });
const entry = (path: string, f: File) => ({ path, getFile: async () => f });

describe('MetadataCache', () => {
	it('reads a file once until it changes', async () => {
		const cache = new MetadataCache();
		const a = file('a.png', png(vrcx('Home', ['Bo'])), 1);

		const first = await cache.read('a.png', a);
		const again = await cache.read('a.png', a);
		const changed = await cache.read('a.png', file('a.png', png(vrcx('Other', [])), 2));

		expect(again).toBe(first);
		expect(changed).not.toBe(first);
		expect(changed.metadata.world.name).toBe('Other');
		expect(first.resolution).toBe('640x480');
	});

	it('reads again after it was told to forget the path', async () => {
		const cache = new MetadataCache();
		const a = file('a.png', png(vrcx('Home', [])), 1);
		const first = await cache.read('a.png', a);

		cache.forget('a.png');

		expect(await cache.read('a.png', a)).not.toBe(first);
	});
});

describe('searchRows', () => {
	it('upstream #565 #627 #754 lists the files holding the query, skips ones without metadata, and keeps the folder order', async () => {
		const entries = [
			entry('custom/location/b/two.png', file('two.png', png(vrcx('Cafe', ['Bo', 'Cy'])))),
			entry('a/none.png', file('none.png', png())),
			entry('a/one.png', file('one.png', png(vrcx('Home', ['Bo'])))),
			entry('a/other.png', file('other.png', png(vrcx('Home', ['Di']))))
		];

		const rows = await searchRows(entries, 'bo', 'Player Name', new MetadataCache(), (t) => `d${t > 0}`);

		expect(rows.map((r) => r.path)).toEqual(['custom/location/b/two.png', 'a/one.png']);
		expect(rows[0]).toMatchObject({ world: 'Cafe', playerCount: 2, resolution: '640x480', match: 'Bo', author: 'Ann', dateFormatted: 'dtrue' });
	});

	it('finds by world name too, and nothing when nothing holds the query', async () => {
		const entries = [entry('x.png', file('x.png', png(vrcx('Home', []))))];

		expect((await searchRows(entries, 'hom', 'World Name', new MetadataCache(), String)).length).toBe(1);
		expect(await searchRows(entries, 'zzz', 'World Name', new MetadataCache(), String)).toEqual([]);
	});
});

describe('sorting', () => {
	const row = (path: string, world: string, dateTime: number): SearchRow => ({ path, dateTime, dateFormatted: '', world, playerCount: 0, resolution: '', match: '', author: '' });
	const rows = [row('1', 'beta', 3), row('2', 'Alpha', 1), row('3', 'gamma', 2)];

	it('sorts text without regard to case, either way, and leaves the input alone', () => {
		expect(sortRows(rows, { key: 'world', asc: true }).map((r) => r.path)).toEqual(['2', '1', '3']);
		expect(sortRows(rows, { key: 'world', asc: false }).map((r) => r.path)).toEqual(['3', '1', '2']);
		expect(rows.map((r) => r.path)).toEqual(['1', '2', '3']);
	});

	it('sorts numbers by value', () => {
		expect(sortRows(rows, { key: 'dateTime', asc: false }).map((r) => r.path)).toEqual(['1', '3', '2']);
	});

	it('a click flips the same column, starts another ascending, and the date newest first', () => {
		expect(nextSort({ key: 'world', asc: true }, 'world')).toEqual({ key: 'world', asc: false });
		expect(nextSort({ key: 'world', asc: false }, 'author')).toEqual({ key: 'author', asc: true });
		expect(nextSort({ key: 'world', asc: true }, 'dateTime')).toEqual({ key: 'dateTime', asc: false });
	});
});
