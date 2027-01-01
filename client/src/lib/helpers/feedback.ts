import { toast } from 'svelte-sonner';
import { m } from '#lib/paraglide/messages.js';
import { ApiError } from '#lib/api/client.js';

// The toasts every page shows the same way.

/** A failed request or action, as the server or the browser worded it. */
export function toastError(err: unknown): void {
	toast.error(ApiError.from(err).message);
}

/**
 * Copies for a caller that says "copied" in its own place, and tells whether it did. A clipboard
 * that refuses, or that the browser does not offer (a page not served over https has none), is
 * said here, so the caller reports the success only and the failure is never said twice.
 */
export async function copyOrSayFailed(text: string): Promise<boolean> {
	try {
		await navigator.clipboard.writeText(text);
		return true;
	} catch {
		toast.error(m.message_copy_failed());
		return false;
	}
}

/** The original's copyToClipboard: copies and says so, or says it could not. */
export async function copyText(text: string, message = 'Copied successfully!'): Promise<boolean> {
	const copied = await copyOrSayFailed(text);
	if (copied) toast.success(message);
	return copied;
}

/**
 * A long job on the PC, as the original's batch screenshot and print jobs report it: a warning
 * that stays while it runs, then "<label> complete" or "<label> failed: <why>".
 */
export async function runBatch(label: string, work: () => Promise<unknown>): Promise<void> {
	const progress = toast.warning(`${label} in progress...`, { duration: Infinity, position: 'bottom-right' });
	try {
		await work();
		toast.success(`${label} complete`);
	} catch (err) {
		toast.error(`${label} failed: ${ApiError.from(err).message}`);
	} finally {
		toast.dismiss(progress);
	}
}
