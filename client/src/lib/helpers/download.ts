import { toast } from 'svelte-sonner';

// Saving a file from the page: a link with `download` that is clicked and dropped, the way a browser
// tab saves what the original's desktop app wrote to disk.

/** Saves what `href` points at (a blob or data URL) as `fileName`. */
export function downloadHref(href: string, fileName: string): void {
	const link = document.createElement('a');
	link.href = href;
	link.download = fileName;
	document.body.appendChild(link);
	link.click();
	link.remove();
}

/** Saves a blob as `fileName`, freeing its object URL afterwards. */
export function downloadBlob(blob: Blob, fileName: string): void {
	const href = URL.createObjectURL(blob);
	try {
		downloadHref(href, fileName);
	} finally {
		URL.revokeObjectURL(href);
	}
}

/** The original's downloadAndSaveJson. */
export function downloadJson(fileName: string, data: unknown): void {
	if (!fileName || !data) return;
	try {
		downloadHref(`data:application/json;charset=utf-8,${encodeURIComponent(JSON.stringify(data, null, 2))}`, `${fileName}.json`);
	} catch {
		toast.error('Failed to download JSON.');
	}
}
