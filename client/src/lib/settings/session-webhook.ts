import { m } from '#lib/paraglide/messages.js';

// The account's webhook (GET/PUT /1/accounts/{id}/webhook) and what the account list says about a
// lost session. The original has neither: it runs on the desk of whoever uses it, so a lost
// session is seen at once. A server that is always on reports it to a webhook instead.

/** The last message the server sent to the webhook and what came of it. */
export type WebhookDeliveryStatus = { at: string; event: string; delivered: boolean; result: string };

/**
 * The webhook as the server shows it. `url` is the masked address (its host and last four
 * characters), empty when none is saved: the address itself never comes back.
 */
export type AccountWebhook = {
	configured: boolean;
	enabled: boolean;
	format: string;
	url: string;
	/** What the one webhook carries: a lost session and its return, and the notifications of its column. */
	sessionAlerts: boolean;
	feedNotifications: boolean;
	lastDelivery?: WebhookDeliveryStatus | null;
};

/** What the server is doing about a lost session; `lostAt` is absent while the session is fine. */
export type AccountSessionStatus = {
	lostAt?: string | null;
	lostReason?: string | null;
	autoLoginAttempts: number;
	nextAutoLoginAt?: string | null;
	failedWebhooks?: number;
	lastWebhookDelivery?: WebhookDeliveryStatus | null;
};

export type Destination = AccountWebhook & {
	id: string;
	name: string;
	legacy: boolean;
	eventKinds?: string[] | null;
};

export function newDestination(): Destination {
	return { id: '', name: '', legacy: false, enabled: false, configured: false, url: '', format: 'discord', sessionAlerts: true, feedNotifications: false, eventKinds: null };
}

export function destinationBody(saved: Destination, draft: Destination) {
	return {
		...webhookSaveBody(saved, { ...draft, urlDraft: draft.url }),
		name: draft.name.trim(),
		eventKinds: draft.eventKinds ?? null
	};
}

export function destinationSummary(row: Destination) {
	const selected = [];
	if (row.sessionAlerts) selected.push(m.view_settings_session_webhook_session_alerts());
	if (row.feedNotifications) selected.push(row.eventKinds == null
		? m.view_settings_session_webhook_all()
		: m.view_settings_session_webhook_summary({ count: row.eventKinds.length }));
	return selected.join(' · ') || m.view_settings_session_webhook_no_messages();
}

export const WEBHOOK_FORMATS = ['discord', 'plain'] as const;

export const webhookFormatLabel = (format: string): string =>
	format === 'plain' ? m.view_settings_session_webhook_format_plain() : m.view_settings_session_webhook_format_discord();

/**
 * The body of a save. The address field shows the masked address once one is saved, so a field
 * left as it was must not be sent back as the address: `url` is left out to keep the saved one,
 * empty to remove it, and anything else replaces it.
 */
export function webhookSaveBody(
	saved: AccountWebhook,
	change: { enabled?: boolean; format?: string; urlDraft?: string; sessionAlerts?: boolean; feedNotifications?: boolean }
): { enabled: boolean; format: string; url?: string; sessionAlerts: boolean; feedNotifications: boolean } {
	const body: { enabled: boolean; format: string; url?: string; sessionAlerts: boolean; feedNotifications: boolean } = {
		enabled: change.enabled ?? saved.enabled,
		format: change.format ?? saved.format,
		sessionAlerts: change.sessionAlerts ?? saved.sessionAlerts,
		feedNotifications: change.feedNotifications ?? saved.feedNotifications
	};
	if (change.urlDraft === undefined) return body;
	const draft = change.urlDraft.trim();
	if (draft !== saved.url) body.url = draft;
	return body;
}

/** Whether the address field holds something to save: a new address, or an emptied field over a saved one. */
export const webhookUrlChanged = (saved: AccountWebhook, urlDraft: string): boolean => urlDraft.trim() !== saved.url;

/** The server's event names in words. */
export function webhookEventLabel(event: string): string {
	switch (event) {
		case 'session_lost':
			return m.view_settings_session_webhook_event_session_lost();
		case 'session_recovered':
			return m.view_settings_session_webhook_event_session_recovered();
		case 'test':
			return m.view_settings_session_webhook_event_test();
		case 'notification':
		case 'notifications':
			return m.view_settings_session_webhook_event_notification();
		default:
			return event;
	}
}

export const webhookDeliveryText = (delivery: WebhookDeliveryStatus, formatAt: (iso: string) => string): string =>
	m.view_settings_session_webhook_last_delivery({ event: webhookEventLabel(delivery.event), at: formatAt(delivery.at), result: delivery.result });

/** Why a lost session is not back, from the server's reason; none yet means the first automatic login is under way. */
export function sessionLostReasonText(reason: string | null | undefined): string {
	switch (reason) {
		case 'auto_login_failed':
			return m.view_settings_accounts_session_reason_auto_login_failed();
		case 'auto_login_paused':
			return m.view_settings_accounts_session_reason_auto_login_paused();
		case 'needs_two_factor':
			return m.view_settings_accounts_session_reason_needs_two_factor();
		case 'password_refused':
			return m.view_settings_accounts_session_reason_password_refused();
		case 'no_saved_password':
			return m.view_settings_accounts_session_reason_no_saved_password();
		case 'primary_password':
			return m.view_settings_accounts_session_reason_primary_password();
		default:
			return m.view_settings_accounts_session_reason_pending();
	}
}

/**
 * What the account list says under an account whose session was lost: when and why, how many
 * automatic logins were tried and when the next is due. Nothing for a session that is fine or an
 * account that was logged out.
 */
export function sessionLostSummary(session: AccountSessionStatus | undefined, formatAt: (iso: string) => string): string {
	if (!session?.lostAt) return '';
	const parts = [m.view_settings_accounts_session_lost_at({ at: formatAt(session.lostAt) }), sessionLostReasonText(session.lostReason)];
	if (session.autoLoginAttempts > 0) parts.push(m.view_settings_accounts_session_auto_login_attempts({ count: session.autoLoginAttempts }));
	if (session.nextAutoLoginAt) parts.push(m.view_settings_accounts_session_next_auto_login({ at: formatAt(session.nextAutoLoginAt) }));
	return parts.join(' · ');
}
