import { describe, expect, test } from 'vitest';
import { getStatusClass } from '../settings/status-presets.svelte.js';
import { USER_STATUSES, ownStatusClass, statusClass, statusDot, statusLabel, statusMenuLabel, userStatusClass } from '../people/user-status.js';

// The original's statusClass and userStatusClass: the status dot's classes.
describe('status dot for a status', () => {
	test('active is the online dot', () => {
		expect(statusClass('active')).toBe('online');
	});

	test('join me, ask me and busy have their own dots', () => {
		expect(statusClass('join me')).toBe('joinme');
		expect(statusClass('ask me')).toBe('askme');
		expect(statusClass('busy')).toBe('busy');
	});

	test('no status and unknown statuses have no dot', () => {
		expect(statusClass(undefined)).toBe('');
		expect(statusClass('offline')).toBe('');
		expect(statusClass('unknown')).toBe('');
	});
});

describe('status dot for a friend', () => {
	test('a friend pending offline shows offline', () => {
		expect(userStatusClass({ state: 'online', status: 'active', location: 'wrld_1:1' }, true)).toBe('status-icon offline');
	});

	// Ask Me used to leave a blank space in place of the status dot.
	test('upstream #48 each status of an online friend has its dot', () => {
		const cases = { active: 'online', 'join me': 'joinme', 'ask me': 'askme', busy: 'busy' };
		for (const [status, dot] of Object.entries(cases)) expect(userStatusClass({ state: 'online', status, location: 'wrld_1:1' }).split(' ')).toContain(dot);
	});

	test('a friend whose location is offline shows offline', () => {
		expect(userStatusClass({ state: '', status: 'active', location: 'offline' })).toBe('status-icon offline');
	});

	test('a private friend without an online state shows offline', () => {
		expect(userStatusClass({ state: '', status: 'busy', location: 'private' })).toBe('status-icon offline');
	});

	test('an active (website) friend gets the active dots', () => {
		expect(userStatusClass({ state: 'active', status: 'join me' })).toBe('status-icon active-joinme');
		expect(userStatusClass({ state: 'active', status: 'active' })).toBe('status-icon active');
	});

	// A shared Android platform value cannot distinguish a phone from a Quest.
	test('upstream #646 an online friend on a phone or headset is marked mobile, a PC one is not', () => {
		expect(userStatusClass({ state: 'online', status: 'active', location: 'wrld_1:1', platform: 'android' })).toBe('status-icon online mobile');
		expect(userStatusClass({ state: 'online', status: 'active', location: 'wrld_1:1', platform: 'standalonewindows' })).toBe('status-icon online');
	});

	test('an unknown status has no dot', () => {
		expect(userStatusClass({ state: 'online', status: 'weird', location: 'wrld_1:1' })).toBe('');
	});
});

describe('status dot for the current user', () => {
	test('is the status alone', () => {
		expect(ownStatusClass('busy')).toBe('status-icon busy');
		expect(ownStatusClass('active', 'standalonewindows')).toBe('status-icon online');
	});

	test('is marked mobile on a platform other than PC', () => {
		expect(ownStatusClass('active', 'android')).toBe('status-icon online mobile');
	});
});

describe('the status dot alone', () => {
	test('is what userStatusClass puts beside status-icon', () => {
		expect(statusDot({ state: 'online', status: 'ask me', location: 'wrld_1:1' })).toBe('askme');
		expect(statusDot({ state: 'active', status: 'busy' })).toBe('active-busy');
		expect(statusDot({ state: 'active', status: 'weird' })).toBe('active');
		expect(statusDot({ state: 'online', status: 'weird', location: 'wrld_1:1' })).toBe('');
	});
});

describe('status labels', () => {
	test('the menus list join me, online, ask me and busy', () => {
		expect(USER_STATUSES.map((s) => [s.value, s.className, s.label])).toEqual([
			['join me', 'joinme', 'Join Me'],
			['active', 'online', 'Online'],
			['ask me', 'askme', 'Ask Me'],
			['busy', 'busy', 'Do Not Disturb']
		]);
	});

	test('the user dialog reads active as Active and anything else as Offline', () => {
		expect(statusLabel('active')).toBe('Active');
		expect(statusLabel('busy')).toBe('Do Not Disturb');
		expect(statusLabel('offline')).toBe('Offline');
		expect(statusLabel(undefined)).toBe('Offline');
	});

	test('a menu label falls back to the value', () => {
		expect(statusMenuLabel('active')).toBe('Online');
		expect(statusMenuLabel('offline')).toBe('Offline');
		expect(statusMenuLabel('weird')).toBe('weird');
	});
});

// The original's useStatusPresets getStatusClass.
describe('preset status dot', () => {
	test('offline has its own dot and an unknown status reads online', () => {
		expect(getStatusClass('busy')).toBe('busy');
		expect(getStatusClass('offline')).toBe('offline');
		expect(getStatusClass('weird')).toBe('online');
	});
});
