import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

// The original's useRecentActions: when invites and invite requests were last sent to someone, so the
// user menu and the friends list can mark them with a clock for a while (Settings > Social > Recent
// Action Icon). As in the original the marks are kept in memory only, so a reload starts without them,
// and a friend request leaves none.

export type RecentAction =
	| 'Invite'
	| 'Invite Photo'
	| 'Invite Message'
	| 'Request Invite'
	| 'Request Invite Photo'
	| 'Request Invite Message';

/** The invite and invite-request actions, the ones the friends list marks. */
export const INVITE_ACTIONS: RecentAction[] = ['Invite', 'Invite Photo', 'Invite Message', 'Request Invite', 'Request Invite Photo', 'Request Invite Message'];

/** The actions still inside the cooldown; the same object when nothing expired. */
export function pruneRecentActions(actions: Record<string, number>, cooldownMs: number, now: number): Record<string, number> {
	const kept = Object.entries(actions).filter(([, at]) => !!at && now - at < cooldownMs);
	return kept.length === Object.keys(actions).length ? actions : Object.fromEntries(kept);
}

/**
 * What a successful request to the server sent: POST …/invites/{id}[/photo] or
 * …/invite-requests/{id}[/photo]. Nothing else is a tracked action.
 */
export function recentActionOf(method: string, path: string, body?: unknown): { userId: string; action: RecentAction } | null {
	if (method !== 'POST') return null;
	const match = path.match(/\/(invites|invite-requests)\/([^/?]+)(\/photo)?(?:\?|$)/);
	if (!match) return null;
	const photo = !!match[3];
	const message = !!body && typeof body === 'object' && (body as { messageSlot?: unknown }).messageSlot != null;
	const action: RecentAction = match[1] === 'invites' ? (photo ? 'Invite Photo' : message ? 'Invite Message' : 'Invite') : photo ? 'Request Invite Photo' : message ? 'Request Invite Message' : 'Request Invite';
	return { userId: decodeURIComponent(match[2]), action };
}

class RecentActions {
	#actions = $state<Record<string, number>>({});
	#enabled = $state(readSetting('VRCX_recentActionCooldownEnabled', false));
	#minutes = $state(readSetting('VRCX_recentActionCooldownMinutes', 60));
	/** Re-read twice a minute so markers expire on screen. */
	#tick = $state(0);

	constructor() {
		if (typeof window === 'undefined') return;
		setInterval(() => {
			this.#purge();
			this.#tick += 1;
		}, 30_000);
	}

	/** The original's purgeExpiredRecentActions: entries past the cooldown are dropped. */
	#purge() {
		this.#actions = pruneRecentActions(this.#actions, this.#minutes * 60_000, Date.now());
	}

	get enabled() {
		return this.#enabled;
	}
	set enabled(value: boolean) {
		this.#enabled = value;
		storeSetting('VRCX_recentActionCooldownEnabled', value);
	}

	get minutes() {
		return this.#minutes;
	}
	set minutes(value: number) {
		this.#minutes = Math.max(1, Math.min(1440, Math.round(value) || 1));
		storeSetting('VRCX_recentActionCooldownMinutes', this.#minutes);
	}

	record(userId: string, action: RecentAction) {
		this.#actions = { ...this.#actions, [`${userId}:${action}`]: Date.now() };
	}

	/** The original's isActionRecent. */
	isRecent(userId: string, ...actions: RecentAction[]): boolean {
		void this.#tick;
		if (!this.#enabled) return false;
		const cooldown = this.#minutes * 60_000;
		return actions.some((action) => {
			const at = this.#actions[`${userId}:${action}`];
			return !!at && Date.now() - at < cooldown;
		});
	}

	/** Records what a successful request to the server sent, so every place that invites is covered. */
	noteRequest(method: string, path: string, body?: unknown) {
		const sent = recentActionOf(method, path, body);
		if (sent) this.record(sent.userId, sent.action);
	}
}

export const recentActions = new RecentActions();
