import { beforeEach, describe, expect, test, vi } from 'vitest';
import { canEditNotificationTimeout, type NotificationSettings, type NotificationSettingsView } from '../notifications/noty.js';

// The settings page's writes through notySettings: one field at a time, the wrist feed's fields
// merged into the rest of them, each saved whole as the server keeps them.
const plan = vi.hoisted(() => ({ destinations: [] as string[], selection: 'stamp' }));
const post = vi.hoisted(() => vi.fn());
const info = vi.hoisted(() => vi.fn());
vi.mock('svelte-sonner', () => ({ toast: { info } }));
const puts = vi.hoisted(() => [] as unknown[]);
const volumes = vi.hoisted(() => [] as number[]);
const stored = vi.hoisted(() => ({ view: undefined as unknown }));
const environment = vi.hoisted(() => ({ browser: false }));
vi.mock('$app/env', () => environment);
vi.mock('../api/client.js', async (original) => ({
	...(await original<typeof import('../api/client.js')>()),
	api: {
		post,
		get: vi.fn(async (path: string) => path.endsWith('/test-webhooks') ? plan : stored.view),
		put: vi.fn(async (_path: string, body: unknown) => (puts.push(body), { ...(stored.view as object), settings: body }))
	}
}));
vi.mock('../api/vrchat-auth.svelte.js', () => ({ ownPath: (rest = '') => `/1/accounts/usr_me${rest}`, vrchatAuth: { ownerUserId: 'usr_me' } }));
vi.mock('../api/live.svelte.js', () => ({ onLiveEvent: () => () => {} }));
vi.mock('../notifications/alarm-sound.js', () => ({
	AlarmPlayer: class {
		kept = async () => null;
		setVolume = (value: number) => volumes.push(value);
	},
	browserAlarmAudio: () => undefined,
	browserAlarmChime: () => undefined,
	desktopAlarmPcm: async () => "AQI=",
	browserAlarmSoundStore: { load: async () => ({ name: "ring.wav", data: new Blob() }) }
}));

const { notySettings, testNotification } = await import('../notifications/noty.svelte.js');

const wrist = { background: true, hideDevices: false, minimal: false, cpuUsage: false, hideUptime: false, pcUptime: false, hour12: false };
const settings = { desktopToast: 'Never', overlayToast: 'Game Running', hidePrivateFromFeed: false, wrist } as unknown as NotificationSettings;

beforeEach(async () => {
	puts.length = 0;
	volumes.length = 0;
	stored.view = { stored: true, settings, doNotDisturb: false } satisfies NotificationSettingsView;
	await notySettings.load();
});

const settled = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('notification settings writes', () => {
	test('desktop audio is uploaded only on explicit copy and can be removed independently', async () => {
		stored.view = { stored: true, settings: { ...settings, notificationAlarmSound: 'ring.wav' }, doNotDisturb: false };
		await notySettings.load();
		expect(puts).toEqual([]);
		await notySettings.toggleDesktopSound();
		expect(puts[0]).toMatchObject({ notificationAlarmSound: 'ring.wav', desktopAlarmPcm: 'AQI=' });
		await notySettings.toggleDesktopSound();
		expect(puts[1]).toMatchObject({ notificationAlarmSound: 'ring.wav', desktopAlarmPcm: '' });
	});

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

// Users pressed Reset in the notification filters and nothing changed. Reset empties the one channel's
// column, which the server reads as the original's defaults, and leaves the other channels alone.
describe('upstream #1038 #1042 resetting a notification filter column', () => {
	test('upstream #1038 #1042 reset saves the channel back to its defaults and keeps the others', async () => {
		stored.view = { stored: true, settings: { ...settings, channels: { desktop: { Invite: 'Always' }, overlay: { Invite: 'Never' } } }, doNotDisturb: false };
		await notySettings.load();
		notySettings.resetChannel('desktop');
		await settled();

		expect(notySettings.settings.channels.desktop).toEqual({});
		expect(puts).toEqual([{ ...settings, channels: { desktop: {}, overlay: { Invite: 'Never' } } }]);
	});
});

// Someone wanted one favorites list announced on the desktop and others in game.
describe('upstream #1930 favorite groups of a channel', () => {
	const saved = () => (puts.at(-1) as NotificationSettings).favoriteGroups;

	test('upstream #1930 a channel gets its own groups, keeps an empty choice, and follows the account again', async () => {
		notySettings.setFavoriteGroups('desktop', ['friend:group_0']);
		await settled();
		expect(puts).toEqual([{ ...settings, favoriteGroups: { desktop: ['friend:group_0'] } }]);
		stored.view = { stored: true, settings: { ...settings, favoriteGroups: { desktop: ['friend:group_0'] } }, doNotDisturb: false };
		await notySettings.load();

		notySettings.setFavoriteGroups('wrist', []);
		await settled();
		expect(saved()).toEqual({ desktop: ['friend:group_0'], wrist: [] });

		notySettings.setFavoriteGroups('desktop', null);
		await settled();
		expect(saved()).toEqual({ wrist: [] });
	});

	test('upstream #1930 resetting a channel drops its own groups and leaves the others', async () => {
		stored.view = { stored: true, settings: { ...settings, channels: { desktop: { Online: 'VIP' } }, favoriteGroups: { desktop: [], tts: ['local:Close'] } }, doNotDisturb: false };
		await notySettings.load();
		notySettings.resetChannel('desktop');
		await settled();
		expect(puts).toEqual([{ ...settings, channels: { desktop: {} }, favoriteGroups: { tts: ['local:Close'] } }]);
	});
});

describe('alarm volume slider', () => {
	// The slider moving is shown and heard at once but not saved; letting it go saves once.
	test('hearing a volume while dragging shows it and sets what sounds, without a save', async () => {
		notySettings.hearNotificationAlarmVolume(40);
		notySettings.hearNotificationAlarmVolume(35);
		await settled();

		expect(notySettings.settings.notificationAlarmVolume).toBe(35);
		expect(volumes).toEqual([40, 35]);
		expect(puts).toEqual([]);
	});

	test('letting the slider go saves the volume once', async () => {
		notySettings.hearNotificationAlarmVolume(40);
		notySettings.setNotificationAlarmVolume(30);
		await settled();

		expect(volumes).toEqual([40, 30]);
		expect(puts).toEqual([{ ...settings, notificationAlarmVolume: 30 }]);
	});
});

test('the timeout applies to XSOverlay and active SteamVR notifications, not OVR Toolkit alone', async () => {
	const toolkit = { xsNotifications: false, overlayNotifications: false, ovrtHudNotifications: true };
	expect(canEditNotificationTimeout(true, toolkit)).toBe(false);
	expect(canEditNotificationTimeout(false, { ...toolkit, xsNotifications: true })).toBe(true);
	const steam = { ...toolkit, overlayNotifications: true };
	expect(canEditNotificationTimeout(false, steam)).toBe(false);
	expect(canEditNotificationTimeout(true, steam)).toBe(true);
	notySettings.setNotificationTimeout(5);
	await settled();
	expect(puts).toEqual([{ ...settings, notificationTimeout: 5000 }]);
});

test('the test button reports the requested channels and explains an empty result', async () => {
	post.mockResolvedValueOnce({ channels: ['overlay', 'webhook'] }).mockResolvedValueOnce({ channels: [] });
	await testNotification(vi.fn());
	expect(post).toHaveBeenCalledWith('/1/accounts/usr_me/notification-settings/test', null, { selection: 'stamp' });
	expect(info).toHaveBeenLastCalledWith('Requested a test notification on SteamVR Overlay, Webhook.');
	await testNotification(vi.fn());
	expect(info).toHaveBeenLastCalledWith(expect.stringContaining('No channel was available'));
});

test('the test waits for confirmation of the named receivers and sends only the previewed selection', async () => {
	post.mockClear();
	plan.destinations = ['Friends (hooks.test/...abcd)', 'Events (ops.test/...efgh)'];
	const ask = vi.fn();
	await testNotification(ask);
	expect(ask).toHaveBeenCalledWith(plan.destinations, expect.any(Function));
	expect(post).not.toHaveBeenCalled();
	post.mockResolvedValueOnce({ channels: ['webhook'] });
	await ask.mock.calls[0][1]();
	expect(post).toHaveBeenCalledWith('/1/accounts/usr_me/notification-settings/test', null, { selection: 'stamp' });
	plan.destinations = [];
});

test('switching accounts invalidates queued writes and stale reads before importing', async () => {
	const { api } = await import('../api/client.js');
	const { vrchatAuth } = await import('../api/vrchat-auth.svelte.js');
	const pending = Promise.withResolvers<NotificationSettingsView>();
	vi.mocked(api.put).mockClear().mockReturnValueOnce(pending.promise);
	notySettings.set('desktopToast', 'Always');
	await settled();
	notySettings.setWrist('minimal', true);
	vrchatAuth.ownerUserId = 'usr_b';
	await notySettings.load();
	pending.resolve({ stored: true, settings: { ...settings, desktopToast: 'Always' }, doNotDisturb: false });
	await settled();
	expect(api.put).toHaveBeenCalledTimes(1);
	expect(notySettings.settings.desktopToast).toBe('Never');
	const stale = Promise.withResolvers<NotificationSettingsView>();
	vi.mocked(api.get).mockReturnValueOnce(stale.promise);
	const load = notySettings.load();
	vrchatAuth.ownerUserId = 'usr_me';
	await notySettings.load();
	post.mockClear();
	stale.resolve({ stored: false, settings, doNotDisturb: false });
	await load;
	expect(post).not.toHaveBeenCalled();
});

test('a notification can use the default voice while the browser loads its voice list', () => {
	const speak = vi.fn();
	environment.browser = true;
	vi.stubGlobal('window', { speechSynthesis: {} });
	vi.stubGlobal('speechSynthesis', { getVoices: () => [], speak });
	vi.stubGlobal('SpeechSynthesisUtterance', class {
		constructor(public text: string) {}
	});
	try {
		notySettings.speak('Hello');
		expect(speak).toHaveBeenCalledWith(expect.objectContaining({ text: 'Hello', voice: null }));
	} finally {
		environment.browser = false;
		vi.unstubAllGlobals();
	}
});
