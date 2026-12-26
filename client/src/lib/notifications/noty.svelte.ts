import { browser } from '$app/env';
import { untrack } from 'svelte';
import { toast } from 'svelte-sonner';
import { PendingEdits } from '#lib/settings/pending-edits.js';
import { listenInOneTab } from './notification-tab.js';
import { accountPath, api } from '#lib/api/client.js';
import { imageSrc } from '#lib/api/links.js';
import { create } from '@bufbuild/protobuf';
import { BrowserDeliverySchema } from '#lib/gen/vrcx_live_pb.js';
import { navNotify, NOTIFICATION_FILTERS_KEY } from '#lib/nav/nav-notify.svelte.js';
import { onHello, onLiveEvent, sendLive } from '#lib/api/live.svelte.js';
import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import { m } from '#lib/paraglide/messages.js';
import { desktopAlarmPcm, AlarmPlayer, browserAlarmAudio, browserAlarmChime, browserAlarmSoundStore } from '#lib/notifications/alarm-sound.js';
import {
	browserNotificationSettings,
	notificationTestResult,
	presentation,
	withFavoriteGroups,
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
	notificationAlarmRepeat: false,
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

	private edits?: PendingEdits<NotificationSettingsView>;
	private owner = '';
	private generation = 0;
	private soundRevision = 0;
	copyingAlarm = $state(false);

	get loaded() { return this.view !== null; }
	get settings(): NotificationSettings { return this.view?.settings ?? EMPTY; }
	get doNotDisturb() { return this.view?.doNotDisturb ?? false; }

	/**
	 * Reads the account's settings. An account that has none yet is offered what this browser kept
	 * in localStorage, once: the server stores it only while it has none, so a second browser, or
	 * this one again, changes nothing. The localStorage copy stays where it is and is not read again.
	 */
	async load() {
		this.edits = undefined;
		this.copyingAlarm = false;
		const generation = ++this.generation;
		this.view = null;
		this.alarmSoundKept = null;
		const account = vrchatAuth.ownerUserId;
		this.owner = account ?? '';
		if (!account) return;
		const current = () => this.generation === generation && vrchatAuth.ownerUserId === account;
		const path = accountPath(account, '/notification-settings');
		void alarm.kept(account).then((name) => {
			if (current()) this.alarmSoundKept = name;
		});
		try {
			let view = await api.get<NotificationSettingsView>(path);
			if (!current()) return;
			if (!view.stored) {
				view = await api.post<NotificationSettingsView>(
					path + '/import',
					browserNotificationSettings(readSetting, { dark: appearance.isDarkMode, hour12: appearance.dtHour12.value })
				);
			}
			if (!current()) return;
			this.view = view;
			this.edits = new PendingEdits(view, current, (next) => this.view = next);
		} catch (err) {
			console.error('Failed to read the notification settings:', err);
		}
	}

	save(change: Partial<NotificationSettings> | ((settings: NotificationSettings) => Partial<NotificationSettings>)) {
		if (!this.edits || this.owner !== vrchatAuth.ownerUserId) return;
		const path = accountPath(this.owner, '/notification-settings');
		void this.edits.save((view) => ({
			...view, settings: { ...view.settings, ...(typeof change === 'function' ? change(view.settings) : change) }
		}), (view) => api.put<NotificationSettingsView>(path, view.settings), toastError);
	}

	/** One setting changed, saved as save() does. */
	set<K extends keyof NotificationSettings>(key: K, value: NotificationSettings[K]) {
		this.save({ [key]: value } as Partial<NotificationSettings>);
	}

	/** One of the wrist feed's settings (the original's wristOverlay config); the server draws the feed with them. */
	setWrist(key: keyof NotificationSettings['wrist'], value: boolean) {
		this.save((s) => ({ wrist: { ...s.wrist, [key]: value } }));
	}

	setScope(channel: Channel, kind: string, value: FilterValue) {
		this.save((s) => ({ channels: { ...s.channels, [channel]: { ...s.channels[channel], [kind]: value } } }));
	}

	/** The favorite groups that count as Favorites on this channel alone; null follows the Social tab's setting. */
	setFavoriteGroups(channel: Channel, groups: string[] | null) {
		this.save((s) => ({ favoriteGroups: withFavoriteGroups(s.favoriteGroups, channel, groups) }));
	}

	/** The channel's column back to the original's defaults, with no favorite groups of its own: the server fills in what is left out. */
	resetChannel(channel: Channel) {
		this.save((s) => ({
			channels: { ...s.channels, [channel]: {} },
			...(s.favoriteGroups?.[channel] && { favoriteGroups: withFavoriteGroups(s.favoriteGroups, channel, null) })
		}));
	}

	async setDoNotDisturb(duration: DoNotDisturbDuration) {
		if (!this.edits || this.owner !== vrchatAuth.ownerUserId) return;
		const path = accountPath(this.owner, '/notification-settings/do-not-disturb');
		await this.edits.save((view) => view, () => api.post<NotificationSettingsView>(path, { duration }), toastError);
	}

	setDoNotDisturbOption(key: 'endOnGameStart' | 'followStatus', value: boolean) {
		this.save((s) => ({ dnd: { ...s.dnd, [key]: value } }));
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
			const generation = this.generation;
			const kept = await alarm.choose(account, file);
			if (account !== vrchatAuth.ownerUserId || generation !== this.generation) return;
			if (!kept) {
				toast.error(m.view_settings_notifications_notifications_notification_alarm_sound_invalid());
				return;
			}
			this.soundRevision++;
			this.alarmSoundKept = kept.name;
			await this.saveDesktopSound(kept.name, '');
		} catch (err) {
			// The browser would not keep it (no room, or storage is off for this site).
			toastError(err);
		}
	}

	// Keep the upload out of optimistic state and every subsequent settings PUT.
	private saveDesktopSound(name: string, pcm: string) {
		if (!this.edits || this.owner !== vrchatAuth.ownerUserId) return;
		const path = accountPath(this.owner, '/notification-settings');
		return this.edits.save((view) => ({
			...view, settings: { ...view.settings, notificationAlarmSound: name, hasDesktopAlarm: !!pcm }
		}), (view) => api.put<NotificationSettingsView>(path, { ...view.settings, desktopAlarmPcm: pcm }), toastError);
	}

	async toggleDesktopSound() {
		const owner = this.owner;
		const generation = this.generation;
		const revision = this.soundRevision;
		const name = this.settings.notificationAlarmSound;
		if (!owner || !name || this.copyingAlarm || owner !== vrchatAuth.ownerUserId) return;
		this.copyingAlarm = true;
		try {
			if (this.settings.hasDesktopAlarm) return await this.saveDesktopSound(name, '');
			const sound = await browserAlarmSoundStore.load(owner);
			if (!sound || sound.name !== name) throw new Error(m.desktop_alarm_unavailable());
			const pcm = await desktopAlarmPcm(sound.data);
			if (generation === this.generation && revision === this.soundRevision && name === this.settings.notificationAlarmSound)
				await this.saveDesktopSound(name, pcm);
		} catch {
			if (generation === this.generation) toast.error(m.desktop_alarm_unavailable());
		} finally {
			if (generation === this.generation) this.copyingAlarm = false;
		}
	}

	/** The original's clearNotificationAlarmSound: the default chime again, here and for the account. */
	async clearAlarmSound() {
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		this.alarmSoundKept = null;
		this.soundRevision++;
		void this.saveDesktopSound('', '');
		try {
			await alarm.clear(account);
		} catch (err) {
			toastError(err);
		}
	}

	/** The Preview button: the alarm as it would sound now, played once whether or not it repeats. The click also lets the browser play sound from this tab later. */
	previewAlarm() {
		playAlarm(this.settings.notificationAlarmVolume, this.settings.notificationAlarmSound !== '');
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
		if ('speechSynthesis' in window) speechSynthesis.cancel();
		if (this.settings.notificationTts === 'Never' && value !== 'Never') this.speak('Notification text-to-speech enabled');
		this.save({ notificationTts: value });
	}

	/** The original's changeTTSVoice: saved, then the voice says its own name. */
	setVoice(index: number) {
		this.ttsVoice = index;
		storeSetting(NOTIFICATION_TTS_VOICE_KEY, String(index));
		const voice = this.voices[index];
		if (!voice) return;
		this.set('desktopVoice', voice.name);
		speechSynthesis.cancel();
		this.speak(voice.name);
	}

	setNotificationTimeout(seconds: number) {
		this.save({ notificationTimeout: Math.max(0, Math.trunc(seconds)) * 1000 });
	}

	updateVoices() {
		if (browser && 'speechSynthesis' in window) this.voices = speechSynthesis.getVoices();
	}

	speak(text: string) {
		if (!browser || !('speechSynthesis' in window)) return;
		const voices = speechSynthesis.getVoices();
		const tts = new SpeechSynthesisUtterance(text);
		// Voices can still be loading at startup. Let the browser use its default until then.
		tts.voice = voices[this.ttsVoice] ?? voices[0] ?? null;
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

/** Carries out the sound: the file this browser keeps for the account when it has a sound of its own, else the default chime; repeated while this tab is not focused when `repeat`. */
function playAlarm(volume: number, custom: boolean, repeat = false) {
	if (!browser) return;
	alarm.play(vrchatAuth.ownerUserId ?? '', volume, custom, repeat).catch((err) => console.error('Failed to play the notification alarm:', err));
}

/** Carries out one notification the server sent: the toast, the speech and the alarm it asks for. */
export function show(n: ShownNotification) {
	const permission = typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
	const p = presentation(n, permission);
	if (p.native) new Notification(p.title, { body: p.body, icon: p.icon ? imageSrc(p.icon) : undefined, tag: `${n.kind},${n.title}` });
	else if (p.inPage) toast(p.title, { description: p.body });
	if (p.speech) notySettings.speak(p.speech);
	if (p.alarm) playAlarm(p.alarm.volume, p.alarm.custom, p.alarm.repeat);
}

/** The original's Send Test Notification: the server sends one through the account's channels. */
export async function testNotification(confirm: (destinations: string[], send: () => Promise<void>) => void) {
	const owner = vrchatAuth.ownerUserId;
	if (!owner) return;
	try {
		const path = ownPath('/notification-settings/test');
		const { destinations, selection } = await api.get<{ destinations: string[]; selection: string }>(path + '-webhooks');
		if (owner !== vrchatAuth.ownerUserId) return;
		const send = async () => {
			if (owner !== vrchatAuth.ownerUserId) return;
			try {
				const result = await api.post<{ channels: Channel[] }>(path, null, { selection });
				if (owner === vrchatAuth.ownerUserId) toast.info(notificationTestResult(result.channels));
			} catch (err) {
				toastError(err);
			}
		};
		if (destinations.length) confirm(destinations, send);
		else await send();
	} catch (err) {
		toastError(err);
	}
}

let started = false;
let playbackOwner = $state('');

/** Reads the settings for the account in use and starts carrying out notifications in this tab once it holds the lock; called once from the layout. */
export function startNoty() {
	if (!browser || started) return;
	started = true;
	notySettings.updateVoices();
	if ('speechSynthesis' in window) speechSynthesis.addEventListener('voiceschanged', () => notySettings.updateVoices());
	$effect.root(() => {
		$effect(() => {
			const accountId = vrchatAuth.ownerUserId ?? '';
			const audio = !!accountId && playbackOwner === accountId;
			const trayEnabled = appearance.notificationIconDot.value;
			const trayDot = trayEnabled && navNotify.hasActivity;
			const notificationsOpen = navNotify.path === '/notification';
			const friendsOpen = navNotify.path === '/friend-log';
			const advertise = (markAllRead = false) => sendLive({ case: 'browserDelivery', value: create(BrowserDeliverySchema, {
				accountId, audio, trayDot, trayEnabled, notificationsOpen, friendsOpen, markAllRead,
				notificationFilters: readSetting<string[]>(NOTIFICATION_FILTERS_KEY, [])
			}) });
			navNotify.syncTray = (markAllRead) => { if (accountId === vrchatAuth.ownerUserId) advertise(markAllRead); };
			advertise();
			return onHello(() => advertise());
		});
		$effect(() => {
			const owner = vrchatAuth.ownerUserId;
			untrack(() => void notySettings.load());
			if (!owner) return;
			const stop = listenInOneTab(owner, () => {
				playbackOwner = owner;
				const unsubscribe = onLiveEvent((event) => {
					if (event.event.case !== 'browserNotification' || event.event.value.accountId !== owner || vrchatAuth.ownerUserId !== owner) return;
					show(event.event.value);
				});
				return () => {
					unsubscribe();
					if (playbackOwner === owner) playbackOwner = '';
				};
			});
			return () => {
				stop();
				alarm.stop();
				if ('speechSynthesis' in window) speechSynthesis.cancel();
			};
		});
	});
}
