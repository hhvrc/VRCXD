import { describe, expect, it } from 'vitest';
import { pruneRecentActions, recentActionOf } from '../api/recent-actions.svelte.js';

describe('pruneRecentActions', () => {
	const now = 10 * 60_000;

	it('drops entries past the cooldown and empty ones', () => {
		const actions = { 'usr_a:Invite': now - 60_000, 'usr_b:Invite': now - 5 * 60_000, 'usr_c:Request Invite': 0 };
		expect(pruneRecentActions(actions, 5 * 60_000, now)).toEqual({ 'usr_a:Invite': now - 60_000 });
	});

	it('returns the same object when nothing expired', () => {
		const actions = { 'usr_a:Invite': now - 60_000 };
		expect(pruneRecentActions(actions, 5 * 60_000, now)).toBe(actions);
	});
});

describe('recentActionOf', () => {
	it('names the invite or invite request a POST sent', () => {
		expect(recentActionOf('POST', '/1/accounts/usr_me/invites/usr_a')).toEqual({ userId: 'usr_a', action: 'Invite' });
		expect(recentActionOf('POST', '/1/accounts/usr_me/invites/usr_a', { messageSlot: 0 })).toEqual({ userId: 'usr_a', action: 'Invite Message' });
		expect(recentActionOf('POST', '/1/accounts/usr_me/invites/usr_a/photo')).toEqual({ userId: 'usr_a', action: 'Invite Photo' });
		expect(recentActionOf('POST', '/1/accounts/usr_me/invite-requests/usr_a?x=1')).toEqual({ userId: 'usr_a', action: 'Request Invite' });
		expect(recentActionOf('GET', '/1/accounts/usr_me/invites/usr_a')).toBeNull();
	});

	it('leaves no mark for a friend request, as the original stopped doing', () => {
		expect(recentActionOf('POST', '/1/accounts/usr_me/friend-requests/usr_a')).toBeNull();
	});
});
