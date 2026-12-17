import { destinationBody, newDestination, destinationSummary } from '../settings/session-webhook.js';
import { describe, expect, test } from 'vitest';
import {
	sessionLostReasonText,
	sessionLostSummary,
	webhookDeliveryText,
	webhookEventLabel,
	webhookFormatLabel,
	webhookSaveBody,
	webhookUrlChanged,
	WEBHOOK_FORMATS,
	type AccountWebhook
} from '../settings/session-webhook.js';

const saved: AccountWebhook = { configured: true, enabled: true, format: 'discord', url: 'discord.com/...WxYz', sessionAlerts: true, feedNotifications: false };
const none: AccountWebhook = { configured: false, enabled: false, format: 'discord', url: '', sessionAlerts: true, feedNotifications: false };
const at = (iso: string) => `<${iso}>`;

describe('saving the webhook', () => {
	test('the switch and the format are saved without touching the address', () => {
		expect(webhookSaveBody(saved, { enabled: false })).toEqual({ enabled: false, format: 'discord', sessionAlerts: true, feedNotifications: false });
		expect(webhookSaveBody(saved, { format: 'plain' })).toEqual({ enabled: true, format: 'plain', sessionAlerts: true, feedNotifications: false });
		expect('url' in webhookSaveBody(saved, { enabled: false })).toBe(false);
	});

	test('what the webhook carries is switched without touching the rest', () => {
		expect(webhookSaveBody(saved, { feedNotifications: true })).toEqual({ enabled: true, format: 'discord', sessionAlerts: true, feedNotifications: true });
		expect(webhookSaveBody(saved, { sessionAlerts: false })).toEqual({ enabled: true, format: 'discord', sessionAlerts: false, feedNotifications: false });
		expect(webhookEventLabel('notification')).toBe('Notification');
		expect(webhookEventLabel('notifications')).toBe('Notification');
	});

	test('the masked address the field shows is never sent back as the address', () => {
		expect(webhookSaveBody(saved, { urlDraft: 'discord.com/...WxYz' })).toEqual({ enabled: true, format: 'discord', sessionAlerts: true, feedNotifications: false });
		expect(webhookSaveBody(saved, { urlDraft: '  discord.com/...WxYz ' })).toEqual({ enabled: true, format: 'discord', sessionAlerts: true, feedNotifications: false });
		expect(webhookUrlChanged(saved, 'discord.com/...WxYz')).toBe(false);
	});

	test('a new address replaces the saved one and an emptied field removes it', () => {
		expect(webhookSaveBody(saved, { urlDraft: ' https://hooks.example/in ' })).toEqual({ enabled: true, format: 'discord', sessionAlerts: true, feedNotifications: false, url: 'https://hooks.example/in' });
		expect(webhookSaveBody(saved, { urlDraft: '' })).toEqual({ enabled: true, format: 'discord', sessionAlerts: true, feedNotifications: false, url: '' });
		expect(webhookUrlChanged(saved, '')).toBe(true);
		expect(webhookUrlChanged(saved, 'https://hooks.example/in')).toBe(true);
	});

	test('with nothing saved an empty field is nothing to save', () => {
		expect(webhookUrlChanged(none, '  ')).toBe(false);
		expect(webhookSaveBody(none, { urlDraft: '' })).toEqual({ enabled: false, format: 'discord', sessionAlerts: true, feedNotifications: false });
		expect(webhookSaveBody(none, { urlDraft: 'https://hooks.example/in' }).url).toBe('https://hooks.example/in');
	});
});

describe('what the page says', () => {
	test('both formats have a name', () => {
		expect(WEBHOOK_FORMATS.map(webhookFormatLabel)).toEqual(['Discord', 'Plain JSON']);
	});

	test('the events are named in words and an unknown one as it is', () => {
		expect(webhookEventLabel('session_lost')).toBe('session lost');
		expect(webhookEventLabel('session_recovered')).toBe('session back');
		expect(webhookEventLabel('test')).toBe('test');
		expect(webhookEventLabel('feed_notification')).toBe('feed_notification');
	});

	test('the last delivery says what was sent, when, and what came of it', () => {
		const text = webhookDeliveryText({ at: '2026-11-25T12:00:00Z', event: 'session_lost', delivered: false, result: 'The receiver answered HTTP 404' }, at);

		expect(text).toBe('Last webhook message: session lost, <2026-11-25T12:00:00Z>: The receiver answered HTTP 404');
	});

	test('every reason the server gives has words, and what only the owner can repair says to log in again', () => {
		const reasons = ['auto_login_failed', 'auto_login_paused', 'needs_two_factor', 'password_refused', 'no_saved_password', 'primary_password'];
		const texts = reasons.map(sessionLostReasonText);

		expect(new Set(texts).size).toBe(reasons.length);
		for (const reason of ['needs_two_factor', 'password_refused', 'no_saved_password', 'primary_password'])
			expect(sessionLostReasonText(reason)).toContain('log in again');
		// No reason yet: the first automatic login has not answered.
		expect(sessionLostReasonText(null)).toBe('the automatic login is under way');
		expect(sessionLostReasonText(undefined)).toBe(sessionLostReasonText(null));
	});
});

describe('a lost session in the account list', () => {
	test('a session that is fine, or an account that was logged out, says nothing', () => {
		expect(sessionLostSummary(undefined, at)).toBe('');
		expect(sessionLostSummary({ autoLoginAttempts: 0 }, at)).toBe('');
		expect(sessionLostSummary({ lostAt: null, autoLoginAttempts: 0 }, at)).toBe('');
	});

	test('a loss the server keeps trying to repair says when, why, how often and when next', () => {
		const text = sessionLostSummary(
			{ lostAt: '2026-11-25T12:00:00Z', lostReason: 'auto_login_failed', autoLoginAttempts: 2, nextAutoLoginAt: '2026-11-25T12:11:00Z' },
			at
		);

		expect(text).toBe(
			'Session lost <2026-11-25T12:00:00Z> · the automatic login could not reach VRChat and is tried again · automatic logins tried: 2 · next try <2026-11-25T12:11:00Z>'
		);
	});

	test('a loss only the owner can repair has no next try', () => {
		const text = sessionLostSummary({ lostAt: '2026-11-25T12:00:00Z', lostReason: 'no_saved_password', autoLoginAttempts: 0 }, at);

		expect(text).toBe('Session lost <2026-11-25T12:00:00Z> · no password is saved: log in again');
	});
});

test('new destinations start disabled and limited feeds distinguish no kinds from all kinds', () => {
	const empty = newDestination();
	expect(empty).toMatchObject({ enabled: false, feedNotifications: false, sessionAlerts: true });
	const saved = { ...empty, id: 'a', name: 'A', configured: true, url: 'hooks.test/...abcd' };
	const draft = { ...saved, name: '  Edited  ', feedNotifications: true, eventKinds: [] };
	expect(destinationBody(saved, draft)).toEqual({ enabled: false, format: 'discord', name: 'Edited', sessionAlerts: true, feedNotifications: true, eventKinds: [] });
	expect(destinationSummary(draft)).toContain('0 event kinds');
	expect(destinationBody(saved, { ...draft, eventKinds: null }).eventKinds).toBeNull();
	expect(destinationBody(saved, { ...draft, url: 'https://hooks.test/replacement', eventKinds: ['invite'] })).toMatchObject({ url: 'https://hooks.test/replacement', eventKinds: ['invite'] });
});
