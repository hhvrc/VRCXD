// The original's screenshot metadata reader (Dotnet/ScreenshotMetadata: ScreenshotHelper, PNGHelper,
// PNGFile): the text chunks of a PNG, read as VRChat's XMP, VRCX's JSON "Description", or the older
// LFS and ScreenshotManager mod formats; and the same chunks removed for Delete Metadata.

export type Vec3 = { x: number; y: number; z: number };
export type ScreenshotPlayer = { id: string; displayName: string; pos?: Vec3 | null };
export type ScreenshotMetadata = {
	application?: string | null;
	version?: number;
	author: { id: string; displayName?: string | null };
	world: { id: string; name?: string | null; instanceId: string };
	players: ScreenshotPlayer[];
	pos?: Vec3 | null;
	timestamp?: string | null;
	note?: string | null;
	error?: string;
};

/** What a file that is not a PNG reads as: the carousel steps past these (upstream 0dfb3344). */
export const INVALID_FILE = 'Invalid file selected. Please select a valid VRChat screenshot.';

const SIGNATURE = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

export type PngChunk = { type: string; start: number; end: number; data: Uint8Array };

export function isPng(bytes: Uint8Array): boolean {
	return bytes.length >= 33 && SIGNATURE.every((b, i) => bytes[i] === b);
}

/** Every chunk in order, including any an old mod appended after IEND, until the data stops making sense. */
export function readChunks(bytes: Uint8Array): PngChunk[] {
	const chunks: PngChunk[] = [];
	const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
	let offset = 8;
	while (offset + 12 <= bytes.length) {
		const length = view.getUint32(offset);
		const type = String.fromCharCode(...bytes.subarray(offset + 4, offset + 8));
		if (!/^[A-Za-z]{4}$/.test(type) || offset + 12 + length > bytes.length) break;
		chunks.push({ type, start: offset, end: offset + 12 + length, data: bytes.subarray(offset + 8, offset + 8 + length) });
		offset += 12 + length;
	}
	return chunks;
}

const utf8 = new TextDecoder();

/** An iTXt chunk's keyword and text (uncompressed, as VRChat and VRCX write them). */
export function readITXt(data: Uint8Array): { keyword: string; text: string; compressed: boolean } {
	const keywordEnd = data.indexOf(0);
	const keyword = utf8.decode(data.subarray(0, keywordEnd));
	const compressed = data[keywordEnd + 1] === 1;
	const languageEnd = data.indexOf(0, keywordEnd + 3);
	const translatedEnd = data.indexOf(0, languageEnd + 1);
	return { keyword, text: utf8.decode(data.subarray(translatedEnd + 1)), compressed };
}

/** The IHDR size as "WxH". */
export function readResolution(bytes: Uint8Array): string {
	const ihdr = readChunks(bytes).find((c) => c.type === 'IHDR');
	if (!ihdr || ihdr.data.length < 8) return '0x0';
	const view = new DataView(ihdr.data.buffer, ihdr.data.byteOffset, 8);
	return `${view.getUint32(0)}x${view.getUint32(4)}`;
}

/** ReadTextMetadata: the XMP first, then VRCX's Description, else an old mod's chunk at the end of the file. */
export function readTextMetadata(bytes: Uint8Array): string[] {
	const chunks = readChunks(bytes);
	const iend = chunks.findIndex((c) => c.type === 'IEND');
	const inSpec = iend < 0 ? chunks : chunks.slice(0, iend + 1);
	const texts = inSpec.filter((c) => c.type === 'iTXt').map((c) => readITXt(c.data));
	const result: string[] = [];
	const xmp = texts.find((t) => t.keyword === 'XML:com.adobe.xmp')?.text;
	const description = texts.find((t) => t.keyword === 'Description')?.text;
	if (xmp) result.push(xmp);
	if (description) result.push(description);
	if (result.length === 0 && chunks.some((c) => c.type === 'sRGB')) {
		const last = [...chunks].reverse().find((c) => c.type === 'iTXt');
		if (last) {
			const legacy = readITXt(last.data);
			if (legacy.keyword === 'Description' && legacy.text) result.push(legacy.text);
		}
	}
	return result;
}

const empty = (): ScreenshotMetadata => ({ author: { id: '' }, world: { id: '', instanceId: '' }, players: [] });

function xmpValue(xml: string, tag: string): string | undefined {
	const element = new RegExp(`<${tag}(?:\\s[^>]*)?>([\\s\\S]*?)</${tag}>`).exec(xml);
	if (element) return decodeXml(element[1].trim());
	const attribute = new RegExp(`\\s${tag}="([^"]*)"`).exec(xml);
	return attribute ? decodeXml(attribute[1]) : undefined;
}

const decodeXml = (s: string) => s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');

/** ParseVRCImage: VRChat's own XMP. Older files have the author id in Author and the world in vrc:World. */
export function parseVrcXmp(source: string): ScreenshotMetadata {
	const xml = source.substring(source.indexOf('<x:xmpmeta'));
	let authorName = xmpValue(xml, 'xmp:Author');
	let authorId = xmpValue(xml, 'vrc:AuthorID');
	const title = /<dc:title[^>]*>[\s\S]*?<rdf:li[^>]*>([\s\S]*?)<\/rdf:li>/.exec(xml)?.[1];
	const worldId = xmpValue(xml, 'vrc:WorldID') || xmpValue(xml, 'vrc:World') || '';
	if (!authorId) {
		authorId = authorName;
		authorName = undefined;
	}
	const dateTime = xmpValue(xml, 'tiff:DateTime');
	return {
		application: xmpValue(xml, 'xmp:CreatorTool') ?? null,
		version: 1,
		author: { id: authorId ?? '', displayName: authorName ?? null },
		world: { id: worldId, instanceId: worldId, name: xmpValue(xml, 'vrc:WorldDisplayName') ?? null },
		players: [],
		timestamp: dateTime && !Number.isNaN(Date.parse(dateTime)) ? dateTime : null,
		note: title !== undefined ? decodeXml(title.trim()) : null
	};
}

const num = (s: string | undefined) => {
	const n = Number.parseFloat(s ?? '');
	return Number.isFinite(n) ? n : 0;
};

/** ParseLfsPicture: the LFS v1/v2, LFS CVR and ScreenshotManager formats. */
export function parseLfs(source: string): ScreenshotMetadata {
	const metadata = empty();
	let parts = source.split('|');
	if (parts[1] === 'cvr') parts = parts.slice(1);
	const application = parts[0];
	const version = Number.parseInt(parts[1], 10);
	metadata.application = application;
	metadata.version = version;
	const isCvr = application === 'cvr';
	if (application === 'screenshotmanager') {
		const author = parts[2].split(',');
		metadata.author = { id: author[0], displayName: author[1] };
		const world = parts[3].split(',');
		metadata.world = { id: world[0], name: world[2], instanceId: `${world[0]}:${world[1]}` };
		return metadata;
	}
	for (let i = 2; i < parts.length; i++) {
		const [key, value] = parts[i].split(':');
		if (!value) continue;
		const values = value.split(',');
		switch (key) {
			case 'author':
				metadata.author = { id: isCvr ? '' : values[0], displayName: isCvr ? `${values[1]} (${values[0]})` : values[1] };
				break;
			case 'world':
				metadata.world = {
					id: isCvr || version === 1 ? '' : values[0],
					instanceId: isCvr || version === 1 ? '' : `${values[0]}:${values[1]}`,
					name: isCvr ? `${values[2]} (${values[0]})` : version === 1 ? value : values[2]
				};
				break;
			case 'pos':
				metadata.pos = { x: num(values[0]), y: num(values[1]), z: num(values[2]) };
				break;
			case 'players':
				for (const player of value.split(';')) {
					const p = player.split(',');
					metadata.players.push({
						id: isCvr ? '' : p[0],
						displayName: isCvr ? `${p[4]} (${p[0]})` : p[4],
						pos: { x: num(p[1]), y: num(p[2]), z: num(p[3]) }
					});
				}
				break;
		}
	}
	return metadata;
}

/** A value from a JSON object whatever the key's case, as the original's deserializer reads it. */
function pick(obj: unknown, key: string): unknown {
	if (!obj || typeof obj !== 'object') return undefined;
	const found = Object.keys(obj).find((k) => k.toLowerCase() === key.toLowerCase());
	return found === undefined ? undefined : (obj as Record<string, unknown>)[found];
}

const str = (v: unknown) => (typeof v === 'string' ? v : v == null ? '' : String(v));
const vec = (v: unknown): Vec3 | null => (v && typeof v === 'object' ? { x: num(str(pick(v, 'x'))), y: num(str(pick(v, 'y'))), z: num(str(pick(v, 'z'))) } : null);

/** VRCX's own JSON, written into the Description chunk. */
export function parseVrcxJson(source: string): ScreenshotMetadata {
	const json = JSON.parse(source) as unknown;
	const author = pick(json, 'author');
	const world = pick(json, 'world');
	const players = pick(json, 'players');
	return {
		application: str(pick(json, 'application')) || null,
		version: Number(pick(json, 'version')) || 0,
		author: { id: str(pick(author, 'id')), displayName: str(pick(author, 'displayName')) || null },
		world: { id: str(pick(world, 'id')), name: str(pick(world, 'name')) || null, instanceId: str(pick(world, 'instanceId')) },
		players: Array.isArray(players) ? players.map((p) => ({ id: str(pick(p, 'id')), displayName: str(pick(p, 'displayName')), pos: vec(pick(p, 'pos')) })) : [],
		pos: vec(pick(json, 'pos')),
		timestamp: str(pick(json, 'timestamp')) || null,
		note: str(pick(json, 'note')) || null
	};
}

/** GetScreenshotMetadata: the metadata, or an error saying there is none. */
export function getScreenshotMetadata(bytes: Uint8Array): ScreenshotMetadata {
	if (!isPng(bytes)) return { ...empty(), error: INVALID_FILE };
	const texts = readTextMetadata(bytes);
	let result = empty();
	try {
		for (const text of texts) {
			let gotVrchat = false;
			if (text.startsWith('<x:xmpmeta')) {
				result = parseVrcXmp(text);
				gotVrchat = true;
			}
			if (text.startsWith('{') && text.endsWith('}')) {
				const vrcx = parseVrcxJson(text);
				if (gotVrchat) {
					result.players = vrcx.players;
					result.world.instanceId = vrcx.world.instanceId;
				} else result = vrcx;
			}
			if (text.startsWith('lfs') || text.startsWith('screenshotmanager')) result = parseLfs(text);
		}
	} catch {
		return { ...empty(), error: 'Failed to parse metadata.' };
	}
	if (!result.application || texts.length === 0) return { ...empty(), error: 'Image has no valid metadata.' };
	return result;
}

/** DeleteTextMetadata with VRChat's too: the file without its XMP and Description chunks. */
export function deleteTextMetadata(bytes: Uint8Array): Uint8Array {
	const drop = readChunks(bytes).filter((c) => {
		if (c.type !== 'iTXt') return false;
		const keyword = readITXt(c.data).keyword;
		return keyword === 'Description' || keyword === 'XML:com.adobe.xmp';
	});
	if (!drop.length) return bytes;
	const parts: Uint8Array[] = [];
	let at = 0;
	for (const c of drop) {
		parts.push(bytes.subarray(at, c.start));
		at = c.end;
	}
	parts.push(bytes.subarray(at));
	const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
	let offset = 0;
	for (const p of parts) {
		out.set(p, offset);
		offset += p.length;
	}
	return out;
}

const FILE_NAME_DATE =
	/VRChat_((\d{3,})x(\d{3,})_(\d{4})-(\d{2})-(\d{2})_(\d{2})-(\d{2})-(\d{2})\.(\d{1,})|(\d{4})-(\d{2})-(\d{2})_(\d{2})-(\d{2})-(\d{2})\.(\d{3})_(\d{3,})x(\d{3,}))/;

/** When the picture was taken: its metadata timestamp, else VRChat's file name, else the file's own date. */
export function screenshotDate(fileName: string, metadata: ScreenshotMetadata, fileDate: number): number {
	if (metadata.timestamp) {
		const t = Date.parse(metadata.timestamp);
		if (t) return t;
	}
	const m = FILE_NAME_DATE.exec(fileName);
	if (m) {
		if (m[2] !== undefined && m[4].length === 4) return Date.parse(`${m[4]}-${m[5]}-${m[6]}T${m[7]}:${m[8]}:${m[9]}`);
		if (m[11] !== undefined && m[11].length === 4) return Date.parse(`${m[11]}-${m[12]}-${m[13]}T${m[14]}:${m[15]}:${m[16]}`);
	}
	return fileDate;
}

export const SEARCH_TYPES = ['Player Name', 'Player ID', 'World Name', 'World ID'] as const;
export type SearchType = (typeof SEARCH_TYPES)[number];

/** FindScreenshots' match rule for one picture, and the matched players for the Match column. */
export function searchMatch(metadata: ScreenshotMetadata, query: string, type: SearchType): { matches: boolean; match: string } {
	const q = query.toLowerCase();
	switch (type) {
		case 'Player Name': {
			const found = metadata.players.filter((p) => p.displayName?.toLowerCase().includes(q));
			return { matches: found.length > 0, match: found.map((p) => p.displayName).join(', ') };
		}
		case 'Player ID': {
			const found = metadata.players.find((p) => p.id === query);
			return { matches: !!found, match: found?.displayName ?? '' };
		}
		case 'World Name':
			return { matches: !!metadata.world.name && metadata.world.name.toLowerCase().includes(q), match: '' };
		case 'World ID':
			return { matches: metadata.world.id === query, match: '' };
	}
}

/** GetLastScreenshot's rule: prints, stickers and emoji folders don't count. */
export const isScreenshotPath = (path: string) => !/(^|[\\/])(Prints|Stickers|Emoji)[\\/]/i.test(path);

// The picked Photos folder as the page holds it: every PNG under it by its path relative to the
// folder, '/' separated ("2026-08/VRChat_....png", "Prints/2026-08/....png"). The functions below
// stand in for what the original asks the disk (Dotnet/AppApi/Common/Screenshot.cs).

/** The upstream ScreenshotMetadata.vue's IMAGE_CATEGORIES: what the Photos/Prints/Stickers/Emoji switch picks. */
export const IMAGE_KINDS = ['Photos', 'Prints', 'Stickers', 'Emoji'] as const;
export type ImageKind = (typeof IMAGE_KINDS)[number];

/** The folder a path is in, '' for a file directly in the picked folder. */
export const folderOf = (path: string) => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');

/** The name shown above the picture: its folder's, or the picked folder's for a file directly in it (the original's currentFolderName). */
export function folderName(path: string, rootName: string): string {
	const folder = folderOf(path);
	return folder ? folder.slice(folder.lastIndexOf('/') + 1) : rootName;
}

/** Which kind a picture is: a Prints, Stickers or Emoji folder anywhere in its path, else a photo (the same rule as isScreenshotPath). */
export function imageKind(path: string): ImageKind {
	const folders = path.split('/').slice(0, -1);
	for (const kind of IMAGE_KINDS.slice(1)) if (folders.some((f) => f.toLowerCase() === kind.toLowerCase())) return kind;
	return 'Photos';
}

/**
 * The newest picture of a kind: GetLastScreenshot for photos and GetLastUGCImage for the others.
 * The original orders by the file's creation time; a browser only knows when it was last written.
 */
export function newestOfKind<T extends { path: string; time: number }>(files: readonly T[], kind: ImageKind): T | undefined {
	let newest: T | undefined;
	for (const f of files) if (imageKind(f.path) === kind && (!newest || f.time > newest.time)) newest = f;
	return newest;
}

const compareFolder = (a: string, b: string) => {
	const la = a.toLowerCase();
	const lb = b.toLowerCase();
	return la < lb ? -1 : la > lb ? 1 : 0;
};

/** The PNGs directly in a folder, in the order the page lists them (GetScreenshotFolderFiles). */
export const filesInFolder = (paths: readonly string[], folder: string) => paths.filter((p) => folderOf(p) === folder);

/**
 * GetAdjacentFolderScreenshots: the PNGs of the nearest folder beside this one that has any, walking
 * its siblings in name order and skipping the Prints, Stickers and Emoji folders. A file directly in
 * the picked folder has no siblings to walk, as the original's photos root has none.
 */
export function adjacentFolderFiles(paths: readonly string[], folder: string, direction: 1 | -1): string[] | null {
	if (!folder) return null;
	const parent = folderOf(folder);
	const excluded = IMAGE_KINDS.slice(1).map((k) => k.toLowerCase());
	const siblings = [...new Set(paths.map(folderOf))]
		.filter((f) => f && folderOf(f) === parent && !excluded.includes(f.slice(f.lastIndexOf('/') + 1).toLowerCase()))
		.sort(compareFolder);
	const index = siblings.indexOf(folder);
	if (index < 0) return null;
	const next = siblings[index + direction];
	// Only folders that hold a PNG are in the list, so the first sibling is the one the original stops at.
	return next === undefined ? null : filesInFolder(paths, next);
}

export type Neighbours = { previousFilePath?: string; nextFilePath?: string; previousFolderFilePath?: string; nextFolderFilePath?: string };

/**
 * GetExtraScreenshotData's carousel paths: the files beside this one, going on into the last file of
 * the folder before or the first of the folder after at an edge, and the first file of each of those
 * folders for the folder buttons.
 */
export function carouselNeighbours(paths: readonly string[], path: string): Neighbours {
	const folder = folderOf(path);
	const files = filesInFolder(paths, folder);
	const index = files.indexOf(path);
	if (index < 0) return {};
	const previousFolder = adjacentFolderFiles(paths, folder, -1);
	const nextFolder = adjacentFolderFiles(paths, folder, 1);
	const result: Neighbours = {};
	const previous = index > 0 ? files[index - 1] : previousFolder?.at(-1);
	const next = index < files.length - 1 ? files[index + 1] : nextFolder?.[0];
	if (previous) result.previousFilePath = previous;
	if (next) result.nextFilePath = next;
	if (previousFolder?.[0]) result.previousFolderFilePath = previousFolder[0];
	if (nextFolder?.[0]) result.nextFolderFilePath = nextFolder[0];
	return result;
}

/**
 * The upstream navigateCarousel: from a target, the first file that can be read, moving on in
 * skipDirection past those that cannot (the folder buttons skip forward, as upstream's do).
 * Stops when the paths run out or come round again.
 */
export async function firstReadable(
	paths: readonly string[],
	start: string | undefined,
	skipDirection: 'previousFilePath' | 'nextFilePath',
	canRead: (path: string) => Promise<boolean>
): Promise<string | null> {
	const seen = new Set<string>();
	for (let path = start; path && !seen.has(path); path = carouselNeighbours(paths, path)[skipDirection]) {
		seen.add(path);
		if (await canRead(path)) return path;
	}
	return null;
}

/** A player's badge in the Players list, as the original's: a star for a favorite friend, a heart for a friend. */
export function friendBadge(userId: string, isFriend: (id: string) => boolean, favorites: ReadonlySet<string>): string {
	if (!userId || !isFriend(userId)) return '';
	return favorites.has(userId) ? '⭐' : '💚';
}

/**
 * The upstream ScreenshotGrid's thumbnail queue: each path asked for once, at most `max` at a
 * time, the rest waiting their turn. A failed load is reported as null so the tile shows a broken
 * picture instead of the error; one that ends after stop() goes to onDiscard so its URL is freed.
 */
export function createThumbnailQueue(
	load: (path: string) => Promise<string | null>,
	onLoaded: (path: string, url: string | null) => void,
	onDiscard: (url: string) => void,
	max = 4
) {
	const requested = new Set<string>();
	const waiting: string[] = [];
	let active = 0;
	let stopped = false;
	async function run(path: string) {
		let url: string | null;
		try {
			url = await load(path);
		} catch {
			url = null; // shown as the tile's broken-picture icon
		}
		active--;
		if (stopped) {
			if (url) onDiscard(url);
		} else onLoaded(path, url);
		pump();
	}
	function pump() {
		while (!stopped && active < max && waiting.length) {
			active++;
			void run(waiting.shift()!);
		}
	}
	return {
		request(path: string) {
			if (!path || requested.has(path)) return;
			requested.add(path);
			waiting.push(path);
			pump();
		},
		/** Forgets what waits; loads under way finish but are not reported. */
		stop() {
			stopped = true;
			waiting.length = 0;
		},
		get active() {
			return active;
		}
	};
}
