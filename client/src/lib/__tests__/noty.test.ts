import { describe, expect, it } from 'vitest';
import {
	browserNotificationSettings,
	DESKTOP_CONDITIONS,
	DO_NOT_DISTURB_DURATIONS,
	doNotDisturbChoice,
	HUD_FILTERS,
	hudFilterLabel,
	NOTY_CHANNELS,
	NOTY_FILTER_OPTIONS,
	PHOTON_FILTER_OPTIONS,
	presentation,
	TTS_CONDITIONS,
	VR_CONDITIONS,
	WRIST_FILTER_OPTIONS,
	type NotificationSettings,
	type ShownNotification
} from '../notifications/noty.js';

// What is left of notifications in the page: the table the settings dialog draws, the one-time
// import of what the browser kept, and carrying out what the server sends. Which notifications
// are raised, where and in what words is the server's (NotificationDeciderTests,
// NotificationMessageTests and NotificationRouterTests there).

const storage = (values: Record<string, unknown>) =>
	<T,>(key: string, fallback: T): T => (key in values ? (values[key] as T) : fallback);

describe('the filter table the dialog draws', () => {
	it("has the original's kinds, each with the scopes its options allow", () => {
		const scopes = (key: string) => [...WRIST_FILTER_OPTIONS, ...PHOTON_FILTER_OPTIONS].find((o) => o.key === key)?.options;
		expect(NOTY_FILTER_OPTIONS).toHaveLength(36);
		// Upstream 8be7d6ce: Bio Change, after Status, with Status's scopes.
		expect(NOTY_FILTER_OPTIONS.findIndex((o) => o.key === 'Bio')).toBe(NOTY_FILTER_OPTIONS.findIndex((o) => o.key === 'Status') + 1);
		expect(scopes('Bio')).toEqual(['Off', 'VIP', 'Friends']);
		expect(PHOTON_FILTER_OPTIONS.map((o) => o.key)).toEqual(['PortalSpawn', 'ChatBoxMessage', 'Blocked', 'Unblocked', 'Muted', 'Unmuted']);
		expect(scopes('OnPlayerJoined')).toEqual(['Off', 'VIP', 'Friends', 'Everyone']);
		expect(scopes('GPS')).toEqual(['Off', 'VIP', 'Friends']);
		expect(scopes('friendRequest')).toEqual(['Off', 'On']);
		// Self Location is the wrist's own row.
		expect(WRIST_FILTER_OPTIONS[0].key).toBe('Location');
		expect(NOTY_FILTER_OPTIONS.some((o) => o.key === 'Location')).toBe(false);
	});

	it('offers a column per channel, the webhook among them, and the wrist in its own dialog', () => {
		expect(NOTY_CHANNELS.map((c) => c.value)).toEqual(['desktop', 'xsOverlay', 'ovrToolkit', 'overlay', 'tts', 'browser', 'webhook']);
		expect(NOTY_CHANNELS.find((c) => c.value === 'webhook')?.label).toBe('Webhook');
		expect(DESKTOP_CONDITIONS.map((c) => c.value)).toEqual(['Never', 'Desktop Mode', 'Inside VR', 'Outside VR', 'Game Running', 'Game Closed', 'Always']);
		expect(TTS_CONDITIONS.map((c) => c.value)).toEqual(['Never', 'Inside VR', 'Game Running', 'Game Closed', 'Always']);
	});

	it("offers the VR tab's overlay conditions and the Photon HUDs' filters", () => {
		expect(VR_CONDITIONS.map((c) => c.value)).toEqual(['Never', 'Game Running', 'Game Closed', 'Always']);
		expect(HUD_FILTERS.map((f) => [f.value, f.label])).toEqual([
			['VIP', 'Favorites'],
			['Friends', 'Friends'],
			['Everyone', 'Everyone']
		]);
		expect(hudFilterLabel('Friends')).toBe('Friends');
		expect(hudFilterLabel('')).toBe('Everyone');
	});
});

describe('the one-time import of what the browser kept', () => {
	it("sends the original's filters and settings as they were stored", () => {
		const body = browserNotificationSettings(
			storage({
				// The original keeps the filters as a JSON string.
				sharedFeedFilters: JSON.stringify({ noty: { Online: 'Friends', boop: 'On' }, wrist: { Location: 'Off', broken: 7 } }),
				VRCX_desktopToast: 'Always',
				VRCX_notificationTTS: 'Game Running',
				VRCX_notificationTimeout: '5000',
				VRCX_notificationOpacity: 80,
				VRCX_xsNotifications: false,
				VRCX_hidePrivateFromFeed: true,
				VRCX_minimalFeed: false,
				VRCX_hideUptimeFromFeed: true
			}),
			{ dark: false, hour12: true }
		);
		// As stored: the server applies the original's upgrades and checks every value.
		expect(body.noty).toEqual({ Online: 'Friends', boop: 'On' });
		expect(body.wrist).toEqual({ Location: 'Off' });
		// Filters from before the original's alarm column: left out, for the server to make.
		expect(body.alarm).toBeUndefined();
		expect('alarm' in JSON.parse(JSON.stringify(body))).toBe(false);
		expect(body.settings).toMatchObject({
			desktopToast: 'Always',
			notificationTts: 'Game Running',
			notificationTimeout: 5000,
			notificationOpacity: 80,
			xsNotifications: false,
			ovrtHudNotifications: true,
			hidePrivateFromFeed: true,
			overlayDark: false
		});
		expect(body.settings.wrist).toEqual({ background: false, hideDevices: false, minimal: false, cpuUsage: false, hideUptime: true, pcUptime: false, hour12: true });
	});

	it("a browser that kept nothing sends the original's single defaults and no filters", () => {
		const body = browserNotificationSettings(storage({}), { dark: true, hour12: false });
		expect(body.noty).toEqual({});
		expect(body.wrist).toEqual({});
		expect(body.settings).toMatchObject({ desktopToast: 'Never', notificationTts: 'Never', overlayToast: 'Game Running', notificationTimeout: 3000, notificationOpacity: 100, notificationPosition: 'topCenter' });
		expect(body.settings.wrist.minimal).toBe(true);
		expect(body.alarm).toBeUndefined();
		expect(body.settings).toMatchObject({ queueReadyAlarm: false, notificationAlarmVolume: 100, notificationAlarmRepeat: false });
	});

	it('upstream #1979 sends the Repeat Alarm switch the browser kept', () => {
		expect(browserNotificationSettings(storage({ VRCX_notificationAlarmRepeat: true }), { dark: true, hour12: false }).settings.notificationAlarmRepeat).toBe(true);
		expect(browserNotificationSettings(storage({ VRCX_notificationAlarmRepeat: 'yes' }), { dark: true, hour12: false }).settings.notificationAlarmRepeat).toBe(false);
	});

	it("sends the old Queue Ready Alarm switch as it was stored, for the server to turn into the alarm's row", () => {
		// The original's initSharedFeedFilters makes alarm['group.queueReady'] = 'On' of it; that
		// upgrade is the server's, so the page only hands over what the browser kept.
		const old = browserNotificationSettings(storage({ sharedFeedFilters: JSON.stringify({ noty: {}, wrist: {} }), VRCX_queueReadyAlarm: true }), { dark: true, hour12: false });
		expect(old.alarm).toBeUndefined();
		expect(old.settings.queueReadyAlarm).toBe(true);
	});

	it("sends the alarm column and volume of a browser that has the original's alarm filter", () => {
		const body = browserNotificationSettings(
			storage({ sharedFeedFilters: JSON.stringify({ noty: {}, wrist: {}, alarm: { 'group.queueReady': 'On', invite: 'VIP', broken: 3 } }), VRCX_notificationAlarmVolume: 35, VRCX_notificationAlarmSound: 'C:/Sounds/ding.mp3' }),
			{ dark: true, hour12: false }
		);
		expect(body.alarm).toEqual({ 'group.queueReady': 'On', invite: 'VIP' });
		expect(body.settings.notificationAlarmVolume).toBe(35);
		// A path on the PC the original ran on is nothing a browser can read: it is not sent.
		expect(JSON.stringify(body)).not.toContain('ding.mp3');
		// An alarm column with nothing in it is still a column: the upgrade has been done.
		expect(browserNotificationSettings(storage({ sharedFeedFilters: { alarm: {} } }), { dark: true, hour12: false }).alarm).toEqual({});
	});

	it('filters stored as an object are read too, and anything else is left out', () => {
		expect(browserNotificationSettings(storage({ sharedFeedFilters: { noty: { GPS: 'VIP' } } }), { dark: true, hour12: false }).noty).toEqual({ GPS: 'VIP' });
		expect(browserNotificationSettings(storage({ sharedFeedFilters: '{not json' }), { dark: true, hour12: false }).noty).toEqual({});
		expect(browserNotificationSettings(storage({ sharedFeedFilters: 12, VRCX_desktopToast: 3 }), { dark: true, hour12: false }).settings.desktopToast).toBe('Never');
	});
});

describe('carrying out what the server sends', () => {
	const sent = (over: Partial<ShownNotification>): ShownNotification => ({ kind: 'Online', title: 'Ann', body: 'has logged in', imageUrl: '', toast: true, speech: '', chime: false, alarmVolume: 0, alarmSound: '', alarmRepeat: false, ...over });

	it("shows a toast as the browser's own notification when allowed, else inside the page", () => {
		expect(presentation(sent({}), 'granted')).toMatchObject({ native: true, inPage: false, title: 'Ann', body: 'has logged in' });
		for (const permission of ['default', 'denied', 'unsupported'] as const) expect(presentation(sent({}), permission)).toMatchObject({ native: false, inPage: true });
		expect(presentation(sent({ title: '' }), 'granted').title).toBe('VRCXD');
		expect(presentation(sent({ imageUrl: 'https://api.vrchat.cloud/a.png' }), 'granted').icon).toBe('https://api.vrchat.cloud/a.png');
	});

	it('speaks and sounds the alarm only when it is sent that, with no toast unless one is asked for', () => {
		expect(presentation(sent({ toast: false, speech: 'Ann has logged in' }), 'granted')).toMatchObject({ native: false, inPage: false, speech: 'Ann has logged in', alarm: null });
		expect(presentation(sent({ toast: false, chime: true, alarmVolume: 100, kind: 'group.queueReady' }), 'default')).toMatchObject({ native: false, inPage: false, speech: '', alarm: { volume: 100, custom: false } });
	});

	it("plays the alarm as loud as it was sent, with the account's own sound when it names one", () => {
		expect(presentation(sent({ chime: true, alarmVolume: 35, alarmSound: 'ding.mp3' }), 'granted')).toMatchObject({ native: true, alarm: { volume: 35, custom: true } });
		// Silent is a volume too: the page does not make it louder.
		expect(presentation(sent({ chime: true, alarmVolume: 0 }), 'granted').alarm).toEqual({ volume: 0, custom: false, repeat: false });
		// A volume or a sound with no alarm asked for sounds nothing.
		expect(presentation(sent({ chime: false, alarmVolume: 80, alarmSound: 'ding.mp3' }), 'granted').alarm).toBeNull();
	});

	it('upstream #1979 repeats the alarm when the server says the account turned Repeat Alarm on', () => {
		expect(presentation(sent({ chime: true, alarmVolume: 50, alarmRepeat: true }), 'granted').alarm).toEqual({ volume: 50, custom: false, repeat: true });
		expect(presentation(sent({ chime: true, alarmVolume: 50 }), 'granted').alarm).toEqual({ volume: 50, custom: false, repeat: false });
	});
});

describe('do not disturb', () => {
	const view = (doNotDisturb: boolean, dnd: Partial<NotificationSettings['dnd']>) => ({ doNotDisturb, settings: { dnd: { indefinite: false, endOnGameStart: false, followStatus: true, ...dnd } } as NotificationSettings });

	it('reads which choice is on from what the server answers', () => {
		expect(doNotDisturbChoice(view(false, {}))).toBe('off');
		// A time that has passed is off: the server says whether it is on.
		expect(doNotDisturbChoice(view(false, { until: '2020-01-01T00:00:00Z' }))).toBe('off');
		expect(doNotDisturbChoice(view(true, { until: '2099-01-01T00:00:00Z' }))).toBe('timed');
		expect(doNotDisturbChoice(view(true, { indefinite: true }))).toBe('untilOff');
		expect(DO_NOT_DISTURB_DURATIONS.map((d) => d.value)).toEqual(['off', '1h', '3h', 'untilOff']);
	});
});
