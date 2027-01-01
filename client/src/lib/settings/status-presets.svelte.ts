import { OFFLINE_STATUS, statusClass } from '#lib/people/user-status.js';

/** The original's getStatusClass for a preset: offline is its own dot, and anything unknown reads online. */
export function getStatusClass(status: string): string {
	return status === OFFLINE_STATUS.value ? OFFLINE_STATUS.className : statusClass(status) || 'online';
}
