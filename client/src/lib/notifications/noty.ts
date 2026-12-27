import { m } from '#lib/paraglide/messages.js';

// The notification settings as the page edits them, and what an open page does with a
// notification the server sends it. Which notifications are raised, on which channel and in what
// words is decided on the server (its notification router, from the original's
// shared/constants/feedFilters.js, notificationMessage.js and the notification store's playNoty);
// nothing here decides that, the notification alarm included. What is left of the original in
// this file is its filter table, for the settings dialog to draw, and its config keys, for the
// one-time import. Its kinds and scopes are held to server/Common/Protos/notification-kinds.json,
// as the server's NotificationKinds is (notification-kinds.test.ts).

export type FilterValue = 'Off' | 'On' | 'VIP' | 'Friends' | 'Everyone';
export type FilterOption = { key: string; name: string; options: FilterValue[]; tooltip?: string; tooltipWarning?: boolean };

export const FILTER_LABEL: Record<FilterValue, string> = {
	get Off() { return m.dialog_shared_feed_filters_off(); },
	get On() { return m.dialog_shared_feed_filters_on(); },
	get VIP() { return m.dialog_shared_feed_filters_favorite(); },
	get Friends() { return m.dialog_shared_feed_filters_friends(); },
	get Everyone() { return m.dialog_shared_feed_filters_everyone(); }
};

/**
 * Where the server can send a notification; each has a scope per kind of event. `alarm` is the
 * original's third filter table (sharedFeedFilters.alarm): the kinds an open page sounds the alarm for.
 */
export type Channel = 'desktop' | 'xsOverlay' | 'ovrToolkit' | 'overlay' | 'tts' | 'browser' | 'webhook' | 'wrist' | 'alarm';

/** The channels the Notification Filters dialog offers; the wrist feed has its own dialog, as in the original. */
export const NOTY_CHANNELS: { value: Channel; label: string }[] = [
	{ value: 'desktop', get label() { return m.view_settings_notifications_channels_desktop(); } },
	{ value: 'xsOverlay', get label() { return m.view_settings_notifications_channels_xsoverlay(); } },
	{ value: 'ovrToolkit', get label() { return m.view_settings_notifications_channels_ovrtoolkit(); } },
	{ value: 'overlay', get label() { return m.view_settings_notifications_channels_overlay(); } },
	{ value: 'tts', get label() { return m.view_settings_notifications_channels_tts(); } },
	{ value: 'browser', get label() { return m.view_settings_notifications_channels_browser(); } },
	{ value: 'webhook', get label() { return m.view_settings_notifications_channels_webhook(); } }
];

// As in the original VrTab, OVR Toolkit does not use the shared timeout.
export function canEditNotificationTimeout(openVr: boolean | undefined, settings: Pick<NotificationSettings, 'xsNotifications' | 'overlayNotifications'>) {
	return settings.xsNotifications || (!!openVr && settings.overlayNotifications);
}

export function notificationTestResult(channels: Channel[]) {
	if (!channels.length) return m.view_settings_notifications_test_empty();
	const labels = channels.map((channel) => {
		if (channel === 'wrist') return m.dialog_shared_feed_filters_wrist();
		if (channel === 'alarm') return m.dialog_shared_feed_filters_alarm();
		return NOTY_CHANNELS.find((item) => item.value === channel)?.label ?? channel;
	});
	return m.view_settings_notifications_test_requested({ channels: labels.join(', ') });
}

const VFE: FilterValue[] = ['Off', 'VIP', 'Friends', 'Everyone'];
const VF: FilterValue[] = ['Off', 'VIP', 'Friends'];
const ON: FilterValue[] = ['Off', 'On'];

export const NOTY_FILTER_OPTIONS: FilterOption[] = [
	{ key: 'OnPlayerJoining', name: 'OnPlayerJoining', options: VF },
	{ key: 'OnPlayerJoined', name: 'OnPlayerJoined', options: VFE },
	{ key: 'OnPlayerLeft', name: 'OnPlayerLeft', options: VFE },
	{ key: 'Online', get name() { return m.view_feed_filters_Online(); }, options: VF },
	{ key: 'Offline', get name() { return m.location_offline(); }, options: VF },
	{ key: 'GPS', get name() { return m.view_feed_filters_GPS(); }, options: VF },
	{ key: 'Status', get name() { return m.table_import_status(); }, options: VF },
	{ key: 'Bio', name: 'Bio Change', options: VF },
	{ key: 'invite', get name() { return m.dialog_launch_invite(); }, options: VF },
	{ key: 'requestInvite', get name() { return m.dialog_user_actions_request_invite(); }, options: VF },
	{ key: 'inviteResponse', get name() { return m.view_notification_filters_inviteResponse(); }, options: VF },
	{ key: 'requestInviteResponse', get name() { return m.view_notification_filters_requestInviteResponse(); }, options: VF },
	{ key: 'boop', get name() { return m.dialog_boop_dialog_header(); }, options: VF },
	{ key: 'friendRequest', get name() { return m.view_notification_filters_friendRequest(); }, options: ON },
	{ key: 'Friend', name: 'New Friend', options: ON },
	{ key: 'Unfriend', get name() { return m.table_friendList_unfriend(); }, options: ON },
	{ key: 'DisplayName', name: 'Display Name Change', options: VF },
	{ key: 'TrustLevel', name: 'Trust Level Change', options: VF },
	{ key: 'groupChange', get name() { return m.view_notification_filters_groupChange(); }, options: ON, tooltip: "When you've left or been kicked from a group, group name changed, group owner changed, role added/removed" },
	{ key: 'group.announcement', get name() { return m.notifications_group_announcement_title(); }, options: ON },
	{ key: 'group.event.created', get name() { return m.notifications_group_event_created_title(); }, options: ON },
	{ key: 'group.event.starting', get name() { return m.notifications_group_event_starting_title(); }, options: ON },
	{ key: 'group.informative', name: 'Group Join', options: ON, tooltip: 'When your request to join a group has been approved' },
	{ key: 'group.invite', get name() { return m.notifications_group_invite_title(); }, options: ON, tooltip: 'When someone invites you to join a group' },
	{ key: 'group.joinRequest', get name() { return m.notifications_group_join_request_title(); }, options: ON, tooltip: "When someone requests to join a group you're a moderator for" },
	{ key: 'group.transfer', get name() { return m.notifications_group_transfer_request_title(); }, options: ON },
	{ key: 'group.queueReady', get name() { return m.notifications_group_queue_ready_title(); }, options: ON },
	{ key: 'instance.closed', get name() { return m.notifications_instance_closed_title(); }, options: ON, tooltip: "When the instance you're in has been closed preventing anyone from joining" },
	{ key: 'VideoPlay', name: 'Video Play', options: ON, tooltip: 'Requires VRCXD YouTube API option enabled', tooltipWarning: true },
	{
		key: 'Event',
		name: 'Miscellaneous Events',
		options: ON,
		tooltip:
			'Misc event from VRC game log: VRC crash auto rejoin, shader keyword limit, joining instance blocked by master, error loading video, audio device changed, error joining instance, kicked from instance, VRChat failing to start OSC server, etc...'
	},
	{ key: 'External', name: 'External App', options: ON },
	{ key: 'BlockedOnPlayerJoined', name: 'Blocked Player Joins', options: VFE },
	{ key: 'BlockedOnPlayerLeft', name: 'Blocked Player Leaves', options: VFE },
	{ key: 'MutedOnPlayerJoined', name: 'Muted Player Joins', options: VFE },
	{ key: 'MutedOnPlayerLeft', name: 'Muted Player Leaves', options: VFE },
	{ key: 'AvatarChange', name: 'Lobby Avatar Change', options: VFE }
];

/** photonFeedFiltersOptions: shown while the PC runs the Photon logger. */
export const PHOTON_FILTER_OPTIONS: FilterOption[] = [
	{ key: 'PortalSpawn', name: 'Portal Spawn', options: VFE },
	{ key: 'ChatBoxMessage', name: 'Lobby ChatBox Message', options: VFE },
	{ key: 'Blocked', name: 'Blocked', options: ON },
	{ key: 'Unblocked', name: 'Unblocked', options: ON },
	{ key: 'Muted', name: 'Muted', options: ON },
	{ key: 'Unmuted', name: 'Unmuted', options: ON }
];

export const WRIST_FILTER_OPTIONS: FilterOption[] = [{ key: 'Location', name: 'Self Location', options: ON }, ...NOTY_FILTER_OPTIONS];

export type Condition = 'Never' | 'Desktop Mode' | 'Inside VR' | 'Outside VR' | 'Game Running' | 'Game Closed' | 'Always';
export const DESKTOP_CONDITIONS: { value: Condition; label: string }[] = [
	{ value: 'Never', get label() { return m.dialog_group_event_edit_ends_values_never(); } },
	{ value: 'Desktop Mode', get label() { return m.view_settings_notifications_notifications_conditions_desktop(); } },
	{ value: 'Inside VR', get label() { return m.view_settings_notifications_notifications_conditions_inside_vr(); } },
	{ value: 'Outside VR', get label() { return m.view_settings_notifications_notifications_conditions_outside_vr(); } },
	{ value: 'Game Running', get label() { return m.view_settings_notifications_notifications_conditions_inside_vrchat(); } },
	{ value: 'Game Closed', get label() { return m.view_settings_notifications_notifications_conditions_outside_vrchat(); } },
	{ value: 'Always', get label() { return m.view_settings_notifications_notifications_conditions_always(); } }
];
export const TTS_CONDITIONS = DESKTOP_CONDITIONS.filter((c) => c.value !== 'Desktop Mode' && c.value !== 'Outside VR');
/** The VR tab's Show VR Notifications choices (the original's overlayToast). */
export const VR_CONDITIONS: { value: Condition; label: string }[] = [
	{ value: 'Never', get label() { return m.view_settings_notifications_notifications_conditions_never(); } },
	{ value: 'Game Running', get label() { return m.view_settings_notifications_notifications_conditions_inside_vrchat(); } },
	{ value: 'Game Closed', get label() { return m.view_settings_notifications_notifications_conditions_outside_vrchat(); } },
	{ value: 'Always', get label() { return m.view_settings_notifications_notifications_conditions_always(); } }
];

/** Whose events the Photon event and timeout HUDs show: favorites, friends or everyone. */
export const HUD_FILTERS: { value: string; label: string }[] = [
	{ value: 'VIP', get label() { return m.view_settings_advanced_photon_event_hud_filter_favorites(); } },
	{ value: 'Friends', get label() { return m.view_settings_advanced_photon_event_hud_filter_friends(); } },
	{ value: 'Everyone', get label() { return m.view_settings_advanced_photon_event_hud_filter_everyone(); } }
];

/** A HUD filter's label; anything that is not one reads Everyone, as the HUDs treat it. */
export const hudFilterLabel = (filter: string) => (HUD_FILTERS.find((f) => f.value === filter) ?? HUD_FILTERS[2]).label;

/** Do Not Disturb as the page turns it on: for an hour, for three, until turned off, or off. */
export type DoNotDisturbDuration = 'off' | '1h' | '3h' | 'untilOff';
export const DO_NOT_DISTURB_DURATIONS: { value: DoNotDisturbDuration; label: string }[] = [
	{ value: 'off', get label() { return m.view_settings_notifications_do_not_disturb_off(); } },
	{ value: '1h', get label() { return m.view_settings_notifications_do_not_disturb_one_hour(); } },
	{ value: '3h', get label() { return m.view_settings_notifications_do_not_disturb_three_hours(); } },
	{ value: 'untilOff', get label() { return m.view_settings_notifications_do_not_disturb_until_off(); } }
];

/** The account's notification settings as the server keeps them (GET/PUT notification-settings). */
export type NotificationSettings = {
	channels: Record<Channel, Record<string, FilterValue>>;
	/**
	 * The favorite friend groups that count as Favorites on a channel ("friend:group_N" or
	 * "local:Name", none picked is every group). A channel left out follows the Social tab's setting.
	 */
	favoriteGroups?: Partial<Record<Channel, string[]>>;
	desktopToast: string;
	afkDesktopToast: boolean;
	browserToast: string;
	notificationTts: string;
	notificationTtsNickName: boolean;
	speechWatches?: import('./speech-watches.js').SpeechWatch[];
	speechWatchCooldownSeconds?: number;
	speechWatchQuietStart?: number;
	speechWatchQuietEnd?: number;
	speechWatchTimeZone?: string;
	overlayToast: string;
	xsNotifications: boolean;
	ovrtHudNotifications: boolean;
	ovrtWristNotifications: boolean;
	overlayNotifications: boolean;
	imageNotifications: boolean;
	/** Milliseconds, as the original keeps it. */
	notificationTimeout: number;
	notificationOpacity: number;
	notificationPosition: string;
	overlayDark: boolean;
	/** 0 to 100. */
	notificationAlarmVolume: number;
	/** The name of the sound chosen for the alarm, empty for the default chime. The file itself is kept in the browser it was chosen in. */
	notificationAlarmSound: string;
	hasDesktopAlarm?: boolean;
	desktopVoice?: string;
	/** The original's Repeat Alarm: an alarm repeats until the tab is focused, for at most a minute. */
	notificationAlarmRepeat: boolean;
	hidePrivateFromFeed: boolean;
	wrist: { background: boolean; hideDevices: boolean; minimal: boolean; cpuUsage: boolean; hideUptime: boolean; pcUptime: boolean; hour12: boolean };
	dnd: { indefinite: boolean; until?: string | null; endOnGameStart: boolean; followStatus: boolean };
};

/** The channels' own favorite groups with one channel's replaced, or taken out (null) so it follows the Social tab's setting again. */
export function withFavoriteGroups(own: NotificationSettings['favoriteGroups'], channel: Channel, groups: string[] | null) {
	const { [channel]: _, ...others } = own ?? {};
	return groups ? { ...others, [channel]: groups } : others;
}

/** What the server answers: `stored` is false while the account has no settings of its own. */
export type NotificationSettingsView = { stored: boolean; settings: NotificationSettings; doNotDisturb: boolean };

/** Which of the choices Do Not Disturb is on right now. */
export function doNotDisturbChoice(view: Pick<NotificationSettingsView, 'doNotDisturb' | 'settings'>): DoNotDisturbDuration | 'timed' {
	if (!view.doNotDisturb) return 'off';
	return view.settings.dnd.indefinite ? 'untilOff' : 'timed';
}

/**
 * What this browser kept before the settings lived on the server, for the one-time import: the
 * original's sharedFeedFilters (a JSON string, or an object) and the single settings beside it,
 * read through `read` (localStorage). The server checks every value, fills in
 * what is missing and stores it only when the account has no settings yet.
 */
export function browserNotificationSettings(read: <T>(key: string, fallback: T) => T, now: { dark: boolean; hour12: boolean }) {
	let filters = read<unknown>('sharedFeedFilters', null);
	if (typeof filters === 'string') {
		try {
			filters = JSON.parse(filters);
		} catch {
			// Not JSON: the server's defaults stand in.
			filters = null;
		}
	}
	const stored = (name: 'noty' | 'wrist' | 'alarm'): Record<string, string> | undefined => {
		const value = filters && typeof filters === 'object' ? (filters as Record<string, unknown>)[name] : null;
		if (!value || typeof value !== 'object') return undefined;
		return Object.fromEntries(Object.entries(value as Record<string, unknown>).filter((entry): entry is [string, string] => typeof entry[1] === 'string'));
	};
	const column = (name: 'noty' | 'wrist') => stored(name) ?? {};
	const text = (key: string, fallback: string) => {
		const value = read<unknown>(key, fallback);
		return typeof value === 'string' ? value : fallback;
	};
	const flag = (key: string, fallback: boolean) => {
		const value = read<unknown>(key, fallback);
		return typeof value === 'boolean' ? value : fallback;
	};
	return {
		noty: column('noty'),
		wrist: column('wrist'),
		// Left out when the filters are from before the original had an alarm column: the server
		// then turns VRCX_queueReadyAlarm into its one row, as the original's initSharedFeedFilters.
		alarm: stored('alarm'),
		settings: {
			desktopToast: text('VRCX_desktopToast', 'Never'),
			afkDesktopToast: flag('VRCX_afkDesktopToast', false),
			notificationTts: text('VRCX_notificationTTS', 'Never'),
			notificationTtsNickName: flag('VRCX_notificationTTSNickName', false),
			overlayToast: text('VRCX_overlayToast', 'Game Running'),
			xsNotifications: flag('VRCX_xsNotifications', true),
			ovrtHudNotifications: flag('VRCX_ovrtHudNotifications', true),
			ovrtWristNotifications: flag('VRCX_ovrtWristNotifications', false),
			overlayNotifications: flag('VRCX_overlayNotifications', true),
			imageNotifications: flag('VRCX_imageNotifications', true),
			notificationTimeout: Number(text('VRCX_notificationTimeout', '3000')) || 0,
			notificationOpacity: Number(read<unknown>('VRCX_notificationOpacity', 100)) || 0,
			notificationPosition: text('VRCX_notificationPosition', 'topCenter'),
			overlayDark: now.dark,
			queueReadyAlarm: flag('VRCX_queueReadyAlarm', false),
			notificationAlarmVolume: Number(read<unknown>('VRCX_notificationAlarmVolume', 100)) || 0,
			notificationAlarmRepeat: flag('VRCX_notificationAlarmRepeat', false),
			hidePrivateFromFeed: flag('VRCX_hidePrivateFromFeed', false),
			wrist: {
				background: flag('VRCX_vrBackgroundEnabled', false),
				hideDevices: flag('VRCX_hideDevicesFromFeed', false),
				minimal: flag('VRCX_minimalFeed', true),
				cpuUsage: flag('VRCX_vrOverlayCpuUsage', false),
				hideUptime: flag('VRCX_hideUptimeFromFeed', false),
				pcUptime: flag('VRCX_pcUptimeOnFeed', false),
				hour12: now.hour12
			}
		}
	};
}

/** A notification the server tells this page to show (the BrowserNotification live event). */
export type ShownNotification = { kind: string; title: string; body: string; imageUrl: string; toast: boolean; speech: string; chime: boolean; alarmVolume: number; alarmSound: string; alarmRepeat: boolean };

/**
 * How the page carries out a notification the server sent: the browser's own notification when the
 * user allowed them (it shows over other windows, as the original's desktop toast), else a toast
 * inside the page; the line to speak; and the alarm, as loud as it was sent and with the account's
 * own sound when it names one, repeating when the account turned Repeat Alarm on. It renders what it was sent and decides nothing about whether
 * there should be a notification.
 */
export function presentation(n: ShownNotification, permission: 'default' | 'denied' | 'granted' | 'unsupported') {
	return {
		native: n.toast && permission === 'granted',
		inPage: n.toast && permission !== 'granted',
		title: n.title || 'VRCXD',
		body: n.body,
		icon: n.imageUrl || undefined,
		speech: n.speech,
		alarm: n.chime ? { volume: n.alarmVolume, custom: n.alarmSound !== '', repeat: n.alarmRepeat } : null
	};
}
