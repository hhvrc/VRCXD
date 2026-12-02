import { beforeEach, describe, expect, test, vi } from 'vitest';
import type { NotificationSettings, NotificationSettingsView } from '../notifications/noty.js';

// The settings page's writes through notySettings: one field at a time, the wrist feed's fields
// merged into the rest of them, each saved whole as the server keeps them.
const puts = vi.hoisted(() => [] as unknown[]);
const stored = vi.hoisted(() => ({ view: undefined as unknown }));
vi.mock('$app/env', () => ({ browser: false }));
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: {
		get: vi.fn(async () => stored.view),
		put: vi.fn(async (_path: string, body: unknown) => (puts.push(body), { ...(stored.view as object), settings: body }))
	}
}));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/usr_me${rest}`, vrchatAuth: { ownerUserId: 'usr_me' } }));
vi.mock('../api/live.svelte.js', () => ({ onLiveEvent: () => () => {} }));
vi.mock('../notifications/alarm-sound.js', () => ({
	AlarmPlayer: class {
		kept = async () => null;
	},
	browserAlarmAudio: () => undefined,
	browserAlarmChime: () => undefined,
	browserAlarmSoundStore: {}
}));

const { notySettings } = await import('../notifications/noty.svelte.js');

const wrist = { background: true, hideDevices: false, minimal: false, cpuUsage: false, hideUptime: false, pcUptime: false, hour12: false };
const settings = { desktopToast: 'Never', overlayToast: 'Game Running', hidePrivateFromFeed: false, wrist } as unknown as NotificationSettings;

beforeEach(async () => {
	puts.length = 0;
	stored.view = { stored: true, settings, doNotDisturb: false } satisfies NotificationSettingsView;
	await notySettings.load();
});

const settled = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('notification settings writes', () => {
	test('set changes one field and saves the settings whole', async () => {
		notySettings.set('desktopToast', 'Always');
		expect(notySettings.settings.desktopToast).toBe('Always');
		await settled();

		expect(puts).toEqual([{ ...settings, desktopToast: 'Always' }]);
	});

	test('setWrist keeps the wrist feed fields it does not change', async () => {
		notySettings.setWrist('minimal', true);
		await settled();

		expect(puts).toEqual([{ ...settings, wrist: { ...wrist, minimal: true } }]);
	});
});
