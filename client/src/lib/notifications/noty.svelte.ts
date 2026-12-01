import { browser } from '$app/env';
import { untrack } from 'svelte';
import { toast } from 'svelte-sonner';
import { api } from '#lib/api/client.js';
import { imageSrc } from '#lib/api/links.js';
import { onLiveEvent } from '#lib/api/live.svelte.js';
import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { hour12Setting } from '#lib/activity/charts.js';
import { toastError } from '#lib/helpers/feedback.js';
import { m } from '#lib/paraglide/messages.js';
import { AlarmPlayer, browserAlarmAudio, browserAlarmChime, browserAlarmSoundStore } from '#lib/notifications/alarm-sound.js';
import {
	browserNotificationSettings,
	presentation,
	type Channel,
	type DoNotDisturbDuration,
	type FilterValue,
	type NotificationSettings,
	type NotificationSettingsView,
	type ShownNotification
} from '#lib/notifications/noty.js';
import { appearance } from '#lib/settings/appearance.svelte.js';
import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

// The page's side of notifications. The server decides what is raised and where (its notification
// router, the port of the original's notification store playNoty and sharedFeed): the PC's toast,
// the overlays, the wrist feed and the webhook need no page at all. What is left here is
//  - the settings the server decides with, read and saved over REST (the Settings page edits them),
//  - the one-time import of the settings this browser kept before they lived on the server,
//  - carrying out what the server sends this page: a toast, a line to speak, the alarm,
//  - the alarm's sound: the file chosen for it is kept in this browser (alarm-sound.ts).
// One tab carries them out: the first to take the "vrcx-noty" lock, so several open tabs do not
// all speak.

const NOTIFICATION_TTS_VOICE_KEY = 'VRCX_notificationTTSVoice';

/** Shown until the server's settings arrive: nothing is on, and the dialogs have no choice marked. */
const EMPTY: NotificationSettings = {
	channels: { desktop: {}, xsOverlay: {}, ovrToolkit: {}, overlay: {}, tts: {}, browser: {}, webhook: {}, wrist: {}, alarm: {} },
	desktopToast: 'Never',
	afkDesktopToast: false,
	browserToast: 'Never',
	notificationTts: 'Never',
	notificationTtsNickName: false,
	overlayToast: 'Game Running',
	xsNotifications: true,
	ovrtHudNotifications: true,
	ovrtWristNotifications: false,
	overlayNotifications: true,
	imageNotifications: true,
	notificationTimeout: 3000,
	notificationOpacity: 100,
	notificationPosition: 'topCenter',
	overlayDark: true,
	notificationAlarmVolume: 100,
	notificationAlarmSound: '',
	hidePrivateFromFeed: false,
	wrist: { background: false, hideDevices: false, minimal: true, cpuUsage: false, hideUptime: false, pcUptime: false, hour12: false },
	dnd: { indefinite: false, until: null, endOnGameStart: false, followStatus: true }
};

const askPermission = () => {
	if (typeof Notification !== 'undefined' && Notification.permission === 'default') void Notification.requestPermission();
};

class NotySettings {
	/** The account's settings as the server last answered them; null until then. */
	view = $state.raw<NotificationSettingsView | null>(null);
	/** The voice's index in speechSynthesis.getVoices(), stored as a string as the original does. It names a voice of this browser, so it stays here. */
	ttsVoice = $state(Number(readSetting<unknown>(NOTIFICATION_TTS_VOICE_KEY, '0')) || 0);
	voices = $state.raw<SpeechSynthesisVoice[]>([]);
	/** The alarm is sounding (the original's isNotificationAlarmPlaying): Preview becomes Stop. */
	alarmPlaying = $state(false);
	/** The name of the alarm sound this browser keeps for the account, or null when it keeps none. */
	alarmSoundKept = $state<string | null>(null);

	private saving: Promise<unknown> = Promise.resolve();
	private queued = 0;

	get loaded() { return this.view !== null; }
	get settings(): NotificationSettings { return this.view?.settings ?? EMPTY; }
	get doNotDisturb() { return this.view?.doNotDisturb ?? false; }

	get desktopToast() { return this.settings.desktopToast; }
	get afkDesktopToast() { return this.settings.afkDesktopToast; }
	get browserToast() { return this.settings.browserToast; }
	get notificationAlarmVolume() { return this.settings.notificationAlarmVolume; }
	get notificationAlarmSound() { return this.settings.notificationAlarmSound; }
	get notificationTTS() { return this.settings.notificationTts; }
	get notificationTTSNickName() { return this.settings.notificationTtsNickName; }
	get overlayToast() { return this.settings.overlayToast; }
	get xsNotifications() { return this.settings.xsNotifications; }
	get overlayNotifications() { return this.settings.overlayNotifications; }
	get notificationPosition() { return this.settings.notificationPosition; }
	get ovrtHudNotifications() { return this.settings.ovrtHudNotifications; }
	get ovrtWristNotifications() { return this.settings.ovrtWristNotifications; }
	get imageNotifications() { return this.settings.imageNotifications; }
	get notificationTimeout() { return this.settings.notificationTimeout; }
	get notificationOpacity() { return this.settings.notificationOpacity; }

	/**
	 * Reads the account's settings. An account that has none yet is offered what this browser kept
	 * in localStorage, once: the server stores it only while it has none, so a second browser, or
	 * this one again, changes nothing. The localStorage copy stays where it is and is not read again.
	 */
	async load() {
		this.view = null;
		this.alarmSoundKept = null;
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		void alarm.kept(account).then((name) => {
			if (vrchatAuth.ownerUserId === account) this.alarmSoundKept = name;
		});
		try {
			let view = await api.get<NotificationSettingsView>(ownPath('/notification-settings'));
			if (!view.stored) {
				view = await api.post<NotificationSettingsView>(
					ownPath('/notification-settings/import'),
					browserNotificationSettings(readSetting, { dark: appearance.isDarkMode, hour12: hour12Setting() })
				);
			}
			this.view = view;
		} catch (err) {
			console.error('Failed to read the notification settings:', err);
		}
	}

	/** Saves a change. Saves go out one after another, each with the settings as they then are, so quick clicks cannot overtake each other. */
	save(change: Partial<NotificationSettings>) {
		if (!this.view) return;
		this.view = { ...this.view, settings: { ...this.view.settings, ...change } };
		this.queued++;
		this.saving = this.saving.then(async () => {
			const settings = this.view?.settings;
			if (!settings) return;
			try {
				const saved = await api.put<NotificationSettingsView>(ownPath('/notification-settings'), settings);
				// A later change is on its way: its answer is the one to show.
				if (this.queued === 1) this.view = saved;
			} catch (err) {
				toastError(err);
				if (this.queued === 1) await this.load();
			} finally {
				this.queued--;
			}
		});
	}

	setScope(channel: Channel, kind: string, value: FilterValue) {
		this.save({ channels: { ...this.settings.channels, [channel]: { ...this.settings.channels[channel], [kind]: value } } });
	}

	/** The channel's column back to the original's defaults: the server fills in what is left out. */
	resetChannel(channel: Channel) {
		this.save({ channels: { ...this.settings.channels, [channel]: {} } });
	}

	async setDoNotDisturb(duration: DoNotDisturbDuration) {
		try {
			this.view = await api.post<NotificationSettingsView>(ownPath('/notification-settings/do-not-disturb'), { duration });
		} catch (err) {
			toastError(err);
		}
	}

	setDoNotDisturbOption(key: 'endOnGameStart' | 'followStatus', value: boolean) {
		this.save({ dnd: { ...this.settings.dnd, [key]: value } });
	}

	setDesktopToast(value: string) {
		this.save({ desktopToast: value });
	}

	setAfkDesktopToast(value: boolean) {
		this.save({ afkDesktopToast: value });
	}

	setBrowserToast(value: string) {
		this.save({ browserToast: value });
		// The browser asks once; without permission the toast shows inside the page instead.
		if (value !== 'Never') askPermission();
	}

	/**
	 * The original's browseNotificationAlarmSound, with the file the browser's own picker gave:
	 * kept in this browser, and its name saved as the account's. A file that is not one of the
	 * audio types, or over 50 MB, is refused and nothing changes.
	 */
	async chooseAlarmSound(file: File) {
		const account = vrchatAuth.ownerUserId;
		if (!account || !this.view) return;
		try {
			const kept = await alarm.choose(account, file);
			if (!kept) {
				toast.error(m.view_settings_notifications_notifications_notification_alarm_sound_invalid());
				return;
			}
			this.alarmSoundKept = kept.name;
			this.save({ notificationAlarmSound: kept.name });
		} catch (err) {
			// The browser would not keep it (no room, or storage is off for this site).
			toastError(err);
		}
	}

	/** The original's clearNotificationAlarmSound: the default chime again, here and for the account. */
	async clearAlarmSound() {
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		this.alarmSoundKept = null;
		this.save({ notificationAlarmSound: '' });
		try {
			await alarm.clear(account);
		} catch (err) {
			toastError(err);
		}
	}

	/** The Preview button: the alarm as it would sound now. The click also lets the browser play sound from this tab later. */
	previewAlarm() {
		playAlarm(this.notificationAlarmVolume, this.notificationAlarmSound !== '');
	}

	stopAlarm() {
		alarm.stop();
	}

	/**
	 * The slider moving: shown and heard at once in what is sounding, and not saved yet. The original
	 * writes its local config on every step; here a save is a request to the server, so it waits for
	 * the slider to be let go.
	 */
	hearNotificationAlarmVolume(value: number) {
		if (this.view) this.view = { ...this.view, settings: { ...this.view.settings, notificationAlarmVolume: value } };
		alarm.setVolume(value);
	}

	/** The original's setNotificationAlarmVolume: saved, and heard at once in what is sounding. */
	setNotificationAlarmVolume(value: number) {
		this.save({ notificationAlarmVolume: value });
		alarm.setVolume(value);
	}

	setNotificationTTS(value: string) {
		if (!browser) return;
		speechSynthesis.cancel();
		if (this.notificationTTS === 'Never' && value !== 'Never') this.speak('Notification text-to-speech enabled');
		this.save({ notificationTts: value });
	}

	setNickName(value: boolean) {
		this.save({ notificationTtsNickName: value });
	}

	/** The original's changeTTSVoice: saved, then the voice says its own name. */
	setVoice(index: number) {
		this.ttsVoice = index;
		storeSetting(NOTIFICATION_TTS_VOICE_KEY, String(index));
		const voice = this.voices[index];
		if (!voice) return;
		speechSynthesis.cancel();
		this.speak(voice.name);
	}

	setNotificationPosition(value: string) {
		this.save({ notificationPosition: value });
	}

	setOverlay(key: 'xsNotifications' | 'ovrtHudNotifications' | 'ovrtWristNotifications' | 'imageNotifications' | 'overlayNotifications', value: boolean) {
		this.save({ [key]: value });
	}

	setOverlayToast(value: string) {
		this.save({ overlayToast: value });
	}

	setNotificationTimeout(seconds: number) {
		this.save({ notificationTimeout: Math.max(0, Math.trunc(seconds)) * 1000 });
	}

	setNotificationOpacity(value: number) {
		this.save({ notificationOpacity: value });
	}

	updateVoices() {
		if (browser && 'speechSynthesis' in window) this.voices = speechSynthesis.getVoices();
	}

	speak(text: string) {
		if (!browser || !('speechSynthesis' in window)) return;
		const voices = speechSynthesis.getVoices();
		if (voices.length === 0) return;
		const tts = new SpeechSynthesisUtterance(text);
		tts.voice = voices[this.ttsVoice < voices.length ? this.ttsVoice : 0];
		speechSynthesis.speak(tts);
	}
}

export const notySettings = new NotySettings();

const alarm = new AlarmPlayer({
	store: browserAlarmSoundStore,
	createAudio: browserAlarmAudio,
	playChime: browserAlarmChime,
	onPlaying: (playing) => (notySettings.alarmPlaying = playing)
});

type WristKey = 'hidePrivateFromFeed' | 'vrBackgroundEnabled' | 'hideDevicesFromFeed' | 'minimalFeed' | 'vrOverlayCpuUsage' | 'hideUptimeFromFeed' | 'pcUptimeOnFeed';
const WRIST_FIELD = { vrBackgroundEnabled: 'background', hideDevicesFromFeed: 'hideDevices', minimalFeed: 'minimal', vrOverlayCpuUsage: 'cpuUsage', hideUptimeFromFeed: 'hideUptime', pcUptimeOnFeed: 'pcUptime' } as const;

/** The original's wristOverlay settings, under its names; the server draws the feed with them. */
export const wristFeedSettings = {
	get hidePrivateFromFeed() { return notySettings.settings.hidePrivateFromFeed; },
	get vrBackgroundEnabled() { return notySettings.settings.wrist.background; },
	get hideDevicesFromFeed() { return notySettings.settings.wrist.hideDevices; },
	/** The bottom bar without labels (VRCX_minimalFeed). */
	get minimalFeed() { return notySettings.settings.wrist.minimal; },
	get vrOverlayCpuUsage() { return notySettings.settings.wrist.cpuUsage; },
	/** Hides how long the game has run (VRCX_hideUptimeFromFeed). */
	get hideUptimeFromFeed() { return notySettings.settings.wrist.hideUptime; },
	get pcUptimeOnFeed() { return notySettings.settings.wrist.pcUptime; },
	set(key: WristKey, value: boolean) {
		if (key === 'hidePrivateFromFeed') notySettings.save({ hidePrivateFromFeed: value });
		else notySettings.save({ wrist: { ...notySettings.settings.wrist, [WRIST_FIELD[key]]: value } });
	}
};

/** Carries out the sound: the file this browser keeps for the account when it has a sound of its own, else the default chime. */
function playAlarm(volume: number, custom: boolean) {
	if (!browser) return;
	alarm.play(vrchatAuth.ownerUserId ?? '', volume, custom).catch((err) => console.error('Failed to play the notification alarm:', err));
}

/** Carries out one notification the server sent: the toast, the speech and the alarm it asks for. */
export function show(n: ShownNotification) {
	const permission = typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
	const p = presentation(n, permission);
	if (p.native) new Notification(p.title, { body: p.body, icon: p.icon ? imageSrc(p.icon) : undefined, tag: `${n.kind},${n.title}` });
	else if (p.inPage) toast(p.title, { description: p.body });
	if (p.speech) notySettings.speak(p.speech);
	if (p.alarm) playAlarm(p.alarm.volume, p.alarm.custom);
}

/** The original's Send Test Notification: the server sends one through the account's channels. */
export async function testNotification() {
	try {
		await api.post<unknown>(ownPath('/notification-settings/test'));
	} catch (err) {
		toastError(err);
	}
}

let started = false;

/** Reads the settings for the account in use and starts carrying out notifications in this tab once it holds the lock; called once from the layout. */
export function startNoty() {
	if (!browser || started) return;
	started = true;
	notySettings.updateVoices();
	if ('speechSynthesis' in window) speechSynthesis.addEventListener('voiceschanged', () => notySettings.updateVoices());
	$effect.root(() => {
		$effect(() => {
			void vrchatAuth.ownerUserId;
			untrack(() => void notySettings.load());
		});
	});
	const run = () => {
		onLiveEvent((event) => {
			if (event.event.case !== 'browserNotification' || event.event.value.accountId !== vrchatAuth.ownerUserId) return;
			show(event.event.value);
		});
		return new Promise<void>(() => {});
	};
	if (navigator.locks) void navigator.locks.request('vrcx-noty', run);
	else void run();
}
