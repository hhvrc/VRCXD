import { describe, expect, it } from 'vitest';
import {
	adjacentFolderFiles,
	carouselNeighbours,
	createThumbnailQueue,
	deleteTextMetadata,
	firstReadable,
	folderName,
	friendBadge,
	getScreenshotMetadata,
	imageKind,
	isScreenshotPath,
	newestOfKind,
	parseLfs,
	readResolution,
	screenshotDate,
	searchMatch
} from '../content/screenshot-metadata.js';

const enc = new TextEncoder();
function chunk(type: string, data: Uint8Array): Uint8Array {
	const out = new Uint8Array(12 + data.length);
	new DataView(out.buffer).setUint32(0, data.length);
	out.set(enc.encode(type), 4);
	out.set(data, 8);
	return out; // CRC left as zero; the reader does not check it, like the original.
}
function itxt(keyword: string, text: string) {
	return chunk('iTXt', new Uint8Array([...enc.encode(keyword), 0, 0, 0, 0, 0, ...enc.encode(text)]));
}
function png(...chunks: Uint8Array[]): Uint8Array {
	const ihdr = new Uint8Array(13);
	new DataView(ihdr.buffer).setUint32(0, 1920);
	new DataView(ihdr.buffer).setUint32(4, 1080);
	const parts = [new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', ihdr), ...chunks, chunk('IDAT', new Uint8Array(4)), chunk('IEND', new Uint8Array())];
	const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
	let o = 0;
	for (const p of parts) {
		out.set(p, o);
		o += p.length;
	}
	return out;
}

const XMP = `<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF><rdf:Description><xmp:CreatorTool>VRChat</xmp:CreatorTool><xmp:Author>Ann</xmp:Author><vrc:WorldID>wrld_1</vrc:WorldID><vrc:WorldDisplayName>Home &amp; Hearth</vrc:WorldDisplayName><vrc:AuthorID>usr_a</vrc:AuthorID><tiff:DateTime>2025-08-01T10:00:00</tiff:DateTime><dc:title><rdf:Alt><rdf:li xml:lang="x-default">Hi</rdf:li></rdf:Alt></dc:title></rdf:Description></rdf:RDF></x:xmpmeta>`;

describe('screenshot metadata', () => {
	it('reads VRChat XMP and the resolution', () => {
		const file = png(itxt('XML:com.adobe.xmp', XMP));
		const m = getScreenshotMetadata(file);
		expect(m.application).toBe('VRChat');
		expect(m.author).toEqual({ id: 'usr_a', displayName: 'Ann' });
		expect(m.world).toEqual({ id: 'wrld_1', instanceId: 'wrld_1', name: 'Home & Hearth' });
		expect(m.note).toBe('Hi');
		expect(readResolution(file)).toBe('1920x1080');
	});

	it('lets VRCX JSON replace the XMP, as the original does', () => {
		const json = JSON.stringify({ application: 'VRCX', version: 1, author: { id: 'usr_a', displayName: 'Ann' }, world: { id: 'wrld_1', name: 'Home', instanceId: 'wrld_1:123' }, players: [{ id: 'usr_b', displayName: 'Bo' }] });
		const m = getScreenshotMetadata(png(itxt('XML:com.adobe.xmp', XMP), itxt('Description', json)));
		expect(m.application).toBe('VRCX');
		expect(m.world.instanceId).toBe('wrld_1:123');
		expect(m.players.map((p) => p.displayName)).toEqual(['Bo']);
		expect(searchMatch(m, 'bo', 'Player Name')).toEqual({ matches: true, match: 'Bo' });
		expect(searchMatch(m, 'usr_b', 'Player ID').matches).toBe(true);
		expect(searchMatch(m, 'hom', 'World Name').matches).toBe(true);
	});

	it('says when there is no metadata, and deletes it', () => {
		expect(getScreenshotMetadata(png()).error).toBe('Image has no valid metadata.');
		const cleaned = deleteTextMetadata(png(itxt('XML:com.adobe.xmp', XMP), itxt('Description', '{"application":"VRCX"}')));
		expect(getScreenshotMetadata(cleaned).error).toBe('Image has no valid metadata.');
		expect(readResolution(cleaned)).toBe('1920x1080');
	});

	it('reads LFS v2', () => {
		const m = parseLfs('lfs|2|author:usr_1,Nat|world:wrld_2,35372,pet park|pos:1,2,3|players:usr_3,0.1,0.2,0.3,Liv;usr_4,1,1,1,Zet');
		expect(m.author).toEqual({ id: 'usr_1', displayName: 'Nat' });
		expect(m.world).toEqual({ id: 'wrld_2', instanceId: 'wrld_2:35372', name: 'pet park' });
		expect(m.players.map((p) => p.displayName)).toEqual(['Liv', 'Zet']);
	});

	it('dates from the file name and skips prints', () => {
		const none = getScreenshotMetadata(png());
		expect(screenshotDate('VRChat_2024-03-05_10-11-12.345_1920x1080.png', none, 0)).toBe(Date.parse('2024-03-05T10:11:12'));
		expect(isScreenshotPath('2024-03/Prints/a.png')).toBe(false);
		expect(isScreenshotPath('2024-03/VRChat_a.png')).toBe(true);
	});
});

// The picked Photos folder as the page lists it, sorted by path.
const FOLDER = [
	'2026-07/a.png',
	'2026-07/b.png',
	'2026-08/c.png',
	'2026-10/d.png',
	'2026-10/e.png',
	'Emoji/x.png',
	'Prints/2026-08/p1.png',
	'Prints/2026-09/p2.png',
	'loose.png'
];

describe('screenshot folders (upstream 3db59411)', () => {
	it('goes on into the next and previous month folder at an edge', () => {
		expect(carouselNeighbours(FOLDER, '2026-07/b.png')).toEqual({ previousFilePath: '2026-07/a.png', nextFilePath: '2026-08/c.png', nextFolderFilePath: '2026-08/c.png' });
		expect(carouselNeighbours(FOLDER, '2026-08/c.png')).toEqual({
			previousFilePath: '2026-07/b.png',
			nextFilePath: '2026-10/d.png',
			previousFolderFilePath: '2026-07/a.png',
			nextFolderFilePath: '2026-10/d.png'
		});
		expect(carouselNeighbours(FOLDER, '2026-10/e.png')).toEqual({ previousFilePath: '2026-10/d.png', previousFolderFilePath: '2026-08/c.png' });
	});

	it('does not walk into the Prints, Stickers and Emoji folders, but walks inside them', () => {
		expect(adjacentFolderFiles(FOLDER, '2026-10', 1)).toBeNull();
		expect(adjacentFolderFiles(FOLDER, 'Prints/2026-08', 1)).toEqual(['Prints/2026-09/p2.png']);
		expect(adjacentFolderFiles(FOLDER, 'Prints/2026-08', -1)).toBeNull();
	});

	it('has no folder beside a file directly in the picked folder', () => {
		expect(adjacentFolderFiles(FOLDER, '', 1)).toBeNull();
		expect(carouselNeighbours(FOLDER, 'loose.png')).toEqual({});
		expect(carouselNeighbours(FOLDER, 'not-in-folder.png')).toEqual({});
	});

	it('orders folders without regard to case, as the original', () => {
		expect(adjacentFolderFiles(['B/1.png', 'a/2.png', 'C/3.png'], 'a', 1)).toEqual(['B/1.png']);
	});

	it('names the folder above the picture', () => {
		expect(folderName('Prints/2026-08/p1.png', 'VRChat')).toBe('2026-08');
		expect(folderName('loose.png', 'VRChat')).toBe('VRChat');
	});

	it('tells the kind of a picture and opens the newest of a kind', () => {
		expect(imageKind('2026-07/a.png')).toBe('Photos');
		expect(imageKind('Prints/2026-08/p1.png')).toBe('Prints');
		expect(imageKind('emoji/x.png')).toBe('Emoji');
		const files = FOLDER.map((path, i) => ({ path, time: i }));
		expect(newestOfKind(files, 'Photos')?.path).toBe('loose.png');
		expect(newestOfKind(files, 'Prints')?.path).toBe('Prints/2026-09/p2.png');
		expect(newestOfKind(files, 'Stickers')).toBeUndefined();
	});

	it('skips files it cannot read, the folder buttons forward', async () => {
		const unreadable = new Set(['2026-08/c.png', '2026-10/d.png']);
		const canRead = async (p: string) => !unreadable.has(p);
		expect(await firstReadable(FOLDER, '2026-08/c.png', 'nextFilePath', canRead)).toBe('2026-10/e.png');
		expect(await firstReadable(FOLDER, '2026-10/d.png', 'previousFilePath', canRead)).toBe('2026-07/b.png');
		expect(await firstReadable(FOLDER, '2026-10/d.png', 'nextFilePath', async () => false)).toBeNull();
	});

	it('marks friends and favorite friends among the players', () => {
		const isFriend = (id: string) => id === 'usr_f' || id === 'usr_v';
		const favorites = new Set(['usr_v']);
		expect(friendBadge('usr_v', isFriend, favorites)).toBe('⭐');
		expect(friendBadge('usr_f', isFriend, favorites)).toBe('💚');
		expect(friendBadge('usr_x', isFriend, favorites)).toBe('');
		expect(friendBadge('', isFriend, favorites)).toBe('');
	});
});

describe('screenshot grid thumbnails', () => {
	it('loads each picture once, at most four at a time', async () => {
		const started: string[] = [];
		const finish = new Map<string, (url: string | null) => void>();
		const loaded: [string, string | null][] = [];
		const queue = createThumbnailQueue(
			(p) => {
				started.push(p);
				return new Promise((resolve) => finish.set(p, resolve));
			},
			(p, url) => loaded.push([p, url]),
			() => {}
		);
		for (const p of ['1', '2', '3', '4', '5', '1']) queue.request(p);
		expect(started).toEqual(['1', '2', '3', '4']);
		finish.get('2')!('blob:2');
		await new Promise((r) => setTimeout(r));
		expect(started).toEqual(['1', '2', '3', '4', '5']);
		expect(loaded).toEqual([['2', 'blob:2']]);
	});

	it('reports a failed load as null and frees what ends after stop', async () => {
		const loaded: [string, string | null][] = [];
		const discarded: string[] = [];
		let release = () => {};
		const queue = createThumbnailQueue(
			async (p) => {
				if (p === 'bad') throw new Error('unreadable');
				await new Promise<void>((r) => (release = r));
				return `blob:${p}`;
			},
			(p, url) => loaded.push([p, url]),
			(url) => discarded.push(url)
		);
		queue.request('bad');
		await new Promise((r) => setTimeout(r));
		expect(loaded).toEqual([['bad', null]]);
		queue.request('slow');
		queue.stop();
		release();
		await new Promise((r) => setTimeout(r));
		expect(discarded).toEqual(['blob:slow']);
		expect(loaded).toHaveLength(1);
	});
});
