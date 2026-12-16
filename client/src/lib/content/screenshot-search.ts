// The screenshot manager's search over a picked folder: what each file read gave (kept, so a second
// search doesn't read the folder again, as the original's metadata cache), the rows a search finds
// and how they are sorted. Kept out of the page so it can be tested.
import {
	getScreenshotMetadata,
	readResolution,
	screenshotDate,
	searchMatch,
	type ScreenshotMetadata,
	type SearchType
} from '#lib/content/screenshot-metadata.js';

export type FileRead = { lastModified: number; metadata: ScreenshotMetadata; resolution: string; dateTime: number };

export type SearchRow = {
	path: string;
	dateTime: number;
	dateFormatted: string;
	world: string;
	playerCount: number;
	resolution: string;
	match: string;
	author: string;
};

/** What reading each file gave, until the file changes. */
export class MetadataCache {
	private readonly reads = new Map<string, FileRead>();

	async read(path: string, file: File): Promise<FileRead> {
		const hit = this.reads.get(path);
		if (hit && hit.lastModified === file.lastModified) return hit;
		const bytes = new Uint8Array(await file.arrayBuffer());
		const metadata = getScreenshotMetadata(bytes);
		const value = { lastModified: file.lastModified, metadata, resolution: readResolution(bytes), dateTime: screenshotDate(file.name, metadata, file.lastModified) };
		this.reads.set(path, value);
		return value;
	}

	forget(path: string): void {
		this.reads.delete(path);
	}
}

/** The rows of the files that hold the query, in the folder's order. A file that can't be read is skipped. */
export async function searchRows(
	entries: readonly { path: string; getFile(): Promise<File> }[],
	query: string,
	type: SearchType,
	cache: MetadataCache,
	formatDate: (dateTime: number) => string // also for 0, which is no date
): Promise<SearchRow[]> {
	const found: SearchRow[] = [];
	for (const entry of entries) {
		const read = await cache.read(entry.path, await entry.getFile());
		if (read.metadata.error) continue;
		const { matches, match } = searchMatch(read.metadata, query, type);
		if (!matches) continue;
		found.push({
			path: entry.path,
			dateTime: read.dateTime,
			dateFormatted: formatDate(read.dateTime),
			world: read.metadata.world.name ?? '',
			playerCount: read.metadata.players.length,
			resolution: read.resolution,
			match,
			author: read.metadata.author.displayName ?? ''
		});
	}
	return found;
}

export type RowSort = { key: keyof SearchRow; asc: boolean };

/** Text sorts without regard to case; the rest by value. */
export function sortRows(rows: readonly SearchRow[], { key, asc }: RowSort): SearchRow[] {
	return [...rows].sort((a, b) => {
		let va: unknown = a[key];
		let vb: unknown = b[key];
		if (typeof va === 'string') va = va.toLowerCase();
		if (typeof vb === 'string') vb = vb.toLowerCase();
		if ((va as number) < (vb as number)) return asc ? -1 : 1;
		if ((va as number) > (vb as number)) return asc ? 1 : -1;
		return 0;
	});
}

/** A click on a column: the same column flips, another starts ascending, except the date, newest first. */
export function nextSort(sort: RowSort, key: keyof SearchRow): RowSort {
	return sort.key === key ? { key, asc: !sort.asc } : { key, asc: key !== 'dateTime' };
}
