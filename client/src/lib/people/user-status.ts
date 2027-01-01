import { m } from '#lib/paraglide/messages.js';

// The VRChat statuses a user can set, as the original's status menus list them (FriendsSidebar's
// and EditProfileDialog's statusOptions): the value VRChat sends, the dot class the original's
// statusClass gives it, and the menu label. Each label is read when shown, so it follows the
// language.
export type UserStatus = { value: string; className: string; readonly label: string };

export const USER_STATUSES: UserStatus[] = [
	{ value: 'join me', className: 'joinme', get label() { return m.dialog_user_status_join_me(); } },
	{ value: 'active', className: 'online', get label() { return m.dialog_user_status_online(); } },
	{ value: 'ask me', className: 'askme', get label() { return m.dialog_user_status_ask_me(); } },
	{ value: 'busy', className: 'busy', get label() { return m.dialog_user_status_busy(); } }
];

/** Offline, which the original's Edit Profile dialog offers moderators only. */
export const OFFLINE_STATUS: UserStatus = { value: 'offline', className: 'offline', get label() { return m.dialog_user_status_offline(); } };

/** The coloured swatch the status automation editors show beside each status, VRCXD's own. */
export const STATUS_SWATCH: Record<string, string> = { 'join me': 'bg-sky-500', active: 'bg-green-500', 'ask me': 'bg-orange-500', busy: 'bg-red-500' };

const userStatus = (status: string | undefined | null) => USER_STATUSES.find((s) => s.value === status);

/** The original's statusClass: the dot colour for a VRChat status ("active" is the plain online green). */
export function statusClass(status: string | undefined | null): string {
	return userStatus(status)?.className ?? '';
}

/**
 * The status as the user dialog and the Photon table name it: "Active" for active, as the
 * original's UserDialog, and Offline for anything that is not a status.
 */
export function statusLabel(status: string | undefined | null): string {
	if (status === 'active') return m.dialog_user_status_active();
	return userStatus(status)?.label ?? m.dialog_user_status_offline();
}

/** A menu's label for a status value, or the value itself when it is not one. */
export function statusMenuLabel(status: string): string {
	return (status === OFFLINE_STATUS.value ? OFFLINE_STATUS : userStatus(status))?.label ?? status;
}

const isMobile = (platform: string | null | undefined) => !!platform && platform !== 'standalonewindows' && platform !== 'web';

/**
 * The dot of the original's userStatusClass, without its status-icon and mobile classes: offline
 * while VRChat reports the friend offline a moment ago, the active-* dots on the website, or
 * nothing for a status that is none.
 */
export function statusDot(user: { state?: string; status?: string; location?: string | null }, pendingOffline = false): string {
	if (pendingOffline) return 'offline';
	if (user.state === 'active') {
		const className = statusClass(user.status);
		return className && className !== 'online' ? `active-${className}` : 'active';
	}
	if (user.state !== 'online' || user.location === 'offline') return 'offline';
	return statusClass(user.status);
}

// The original's userStatusClass for avatar dots, over the server's friend rows.
export function userStatusClass(user: { state?: string; status?: string; location?: string | null; platform?: string | null }, pendingOffline = false): string {
	const dot = statusDot(user, pendingOffline);
	if (!dot) return '';
	return ['status-icon', dot, isMobile(user.platform) && user.state === 'online' ? 'mobile' : ''].filter(Boolean).join(' ');
}

/** Own status dot: the status alone, as the original does for the current user. */
export function ownStatusClass(status: string, platform?: string | null): string {
	return ['status-icon', statusClass(status), isMobile(platform) ? 'mobile' : ''].filter(Boolean).join(' ');
}
