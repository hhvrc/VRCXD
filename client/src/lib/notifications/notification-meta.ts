import Ban from '@lucide/svelte/icons/ban';
import BellOff from '@lucide/svelte/icons/bell-off';
import Check from '@lucide/svelte/icons/check';
import LinkIcon from '@lucide/svelte/icons/link';
import MessageCircle from '@lucide/svelte/icons/message-circle';
import Reply from '@lucide/svelte/icons/reply';
import Tag from '@lucide/svelte/icons/tag';
import X from '@lucide/svelte/icons/x';
import { groupHref, userHref, worldHref } from '#lib/api/links.js';
import type { Notification } from '#lib/api/types.js';
import { fromNow as relativeTime } from '#lib/helpers/format.js';
import { m } from '#lib/paraglide/messages.js';

// What the Notifications page and the notification center share: type names, categories, links and
// which buttons a notification gets.
export type NotificationDetails = {
	location?: string;
	emojiId?: string;
	emojiVersion?: number | string;
	worldId?: string;
	worldName?: string;
	groupName?: string;
	groupId?: string;
	imageUrl?: string;
	inviteMessage?: string;
	requestMessage?: string;
	responseMessage?: string;
};

/** The types the Notifications page's filter offers, in the original's order (Notification.vue). */
export const NOTIFICATION_FILTER_TYPES = [
	'requestInvite',
	'invite',
	'requestInviteResponse',
	'inviteResponse',
	'friendRequest',
	'ignoredFriendRequest',
	'message',
	'boop',
	'event.announcement',
	'groupChange',
	'group.announcement',
	'group.informative',
	'group.invite',
	'group.joinRequest',
	'group.transfer',
	'group.queueReady',
	'group.event.created',
	'group.event.starting',
	'moderation.warning.group',
	'moderation.report.closed',
	'moderation.contentrestriction',
	'instance.closed',
	'economy.alert',
	'twitchdrop.fulfilled',
	'hypetrain.reward'
];

// The original's view.notification.filters names. Each is read when it is shown, so it follows the
// language.
export const NOTIFICATION_LABELS: Record<string, string> = {
	get requestInvite() { return m.view_notification_filters_requestInvite(); },
	get invite() { return m.view_notification_filters_invite(); },
	get requestInviteResponse() { return m.view_notification_filters_requestInviteResponse(); },
	get inviteResponse() { return m.view_notification_filters_inviteResponse(); },
	get friendRequest() { return m.view_notification_filters_friendRequest(); },
	get ignoredFriendRequest() { return m.view_notification_filters_ignoredFriendRequest(); },
	get message() { return m.view_notification_filters_message(); },
	get boop() { return m.view_notification_filters_boop(); },
	get 'event.announcement'() { return m.view_notification_filters_event_announcement(); },
	get groupChange() { return m.view_notification_filters_groupChange(); },
	get 'group.announcement'() { return m.view_notification_filters_group_announcement(); },
	get 'group.informative'() { return m.view_notification_filters_group_informative(); },
	get 'group.invite'() { return m.view_notification_filters_group_invite(); },
	get 'group.joinRequest'() { return m.view_notification_filters_group_joinRequest(); },
	get 'group.transfer'() { return m.view_notification_filters_group_transfer(); },
	get 'group.queueReady'() { return m.view_notification_filters_group_queueReady(); },
	get 'group.event.created'() { return m.view_notification_filters_group_event_created(); },
	get 'group.event.starting'() { return m.view_notification_filters_group_event_starting(); },
	get 'moderation.warning.group'() { return m.view_notification_filters_moderation_warning_group(); },
	get 'moderation.report.closed'() { return m.view_notification_filters_moderation_report_closed(); },
	get 'moderation.contentrestriction'() { return m.view_notification_filters_moderation_contentrestriction(); },
	get 'moderation.sanction'() { return m.view_notification_filters_moderation_sanction(); },
	get 'instance.closed'() { return m.view_notification_filters_instance_closed(); },
	get 'instance.announcement'() { return m.view_notification_filters_instance_announcement(); },
	get 'badge.earned'() { return m.view_notification_filters_badge_earned(); },
	get 'vrcplus.gift'() { return m.view_notification_filters_vrcplus_gift(); },
	get 'economy.received.gift'() { return m.view_notification_filters_economy_received_gift(); },
	get 'economy.alert'() { return m.view_notification_filters_economy_alert(); },
	get 'twitchdrop.fulfilled'() { return m.view_notification_filters_twitchdrop_fulfilled(); },
	get 'hypetrain.reward'() { return m.view_notification_filters_hypetrain_reward(); }
};

export const notificationLabel = (type: string) => NOTIFICATION_LABELS[type] ?? type;

export const FRIEND_NOTIFICATION_TYPES: ReadonlySet<string> = new Set(['friendRequest', 'ignoredFriendRequest', 'invite', 'requestInvite', 'inviteResponse', 'requestInviteResponse', 'boop']);
const GROUP_PREFIXES = ['group.', 'moderation.'];
const GROUP_EXACT = new Set(['groupChange', 'event.announcement']);

/** The original's getNotificationCategory. */
export function notificationCategory(type: string | undefined): 'friend' | 'group' | 'other' {
	if (!type) return 'other';
	if (FRIEND_NOTIFICATION_TYPES.has(type)) return 'friend';
	if (GROUP_EXACT.has(type) || GROUP_PREFIXES.some((p) => type.startsWith(p))) return 'group';
	return 'other';
}

export function detailsOf(row: Notification): NotificationDetails {
	const value = row.details;
	if (!value) return {};
	if (typeof value !== 'string') return value as NotificationDetails;
	try {
		return JSON.parse(value) as NotificationDetails;
	} catch {
		return {};
	}
}

/**
 * The group a notification is about: its sender when that is a group, otherwise the group its
 * details name. The original's groupId in NotificationItem and the Notifications columns.
 */
export function notificationGroupId(row: Notification): string {
	const sender = typeof row.senderUserId === 'string' ? row.senderUserId : '';
	return sender.startsWith('grp_') ? sender : detailsOf(row).groupId || '';
}

/** A join request for a group that is known gets Open moderation, which opens the tool on Invites > Join. */
export function canOpenModeration(row: Notification): boolean {
	return row.type === 'group.joinRequest' && !!notificationGroupId(row);
}

/**
 * The original's applyBoopLegacyHandling, applied when shown: a boop's text is its title, with a
 * default emoji's name after it, and its picture is the emoji file VRChat names in the details.
 */
export function boopView(row: Notification): { text: string; imageUrl?: string } | undefined {
	if (row.type !== 'boop' || !row.title) return undefined;
	const { emojiId, emojiVersion } = detailsOf(row);
	if (emojiId?.startsWith('default_')) return { text: `${row.title} ${emojiId.replace('default_', '')}` };
	return { text: row.title, imageUrl: emojiId ? `https://api.vrchat.cloud/api/1/file/${emojiId}/${emojiVersion ?? 1}` : undefined };
}

export function linkHref(link: string | null | undefined): string | undefined {
	if (!link) return undefined;
	const [kind, rest] = link.split(/:(.*)/s);
	if (kind === 'group') return groupHref(rest);
	if (kind === 'user') return userHref(rest);
	if (kind === 'event') return rest?.includes(',') ? groupHref(rest.split(',')[0]) : undefined;
	if (kind === 'world') return worldHref(rest);
	return undefined;
}

export type NotificationResponse = NonNullable<Notification['responses']>[number];

/**
 * What answering with a response does, as the original's NotificationItem: a link response opens
 * what it names in place (the original's openNotificationLink shows the dialog, here the page is
 * opened in the app), or a web address in a new tab; a boop's reply opens the boop dialog; any
 * other response is sent to VRChat.
 */
export type RespondAction = { kind: 'navigate'; href: string } | { kind: 'external'; link: string } | { kind: 'boop' } | { kind: 'respond' };

export function respondAction(row: Notification, response: NotificationResponse): RespondAction {
	if (response.type === 'link') {
		const href = linkHref(response.data);
		return href ? { kind: 'navigate', href } : { kind: 'external', link: response.data };
	}
	if (response.icon === 'reply' && row.type === 'boop') return { kind: 'boop' };
	return { kind: 'respond' };
}

/**
 * The web address a notification's link opens, if it is one. Whoever sent the notification chose
 * it, so it goes through openExternalLink, which shows the address and asks first.
 */
export function webLink(link: string | null | undefined): string | undefined {
	return link && /^https?:\/\//i.test(link) && URL.canParse(link) ? link : undefined;
}

/**
 * Whether a response is asked about before it is sent. The original sends every one at once; here
 * taking over a group, answering a moderation notice and blocking somebody wait for a confirmation.
 */
export const asksBeforeResponding = (row: Notification, response: NotificationResponse): boolean =>
	row.type === 'group.transfer' || row.type.startsWith('moderation.') || response.icon === 'ban' || response.type === 'block';

/** What that confirmation says: the answer, and the notification it answers. */
export function respondQuestion(row: Notification, response: NotificationResponse): string {
	const about = [row.senderDisplayName || detailsOf(row).groupName, row.title, row.message].filter(Boolean);
	return [m.view_notification_respond_confirm({ type: notificationLabel(row.type), response: response.text }), [...new Set(about)].join('\n')].filter(Boolean).join('\n\n');
}

/** Whether the row, as it is now, still offers this very response. */
export const stillOffers = (row: Notification, response: NotificationResponse): boolean =>
	!isNotificationExpired(row) && !!row.responses?.some((r) => r.type === response.type && r.data === response.data && r.text === response.text);

/** Who to boop back: the sender, or the user the boop links to, by which the server finds the boops to hide. */
export function boopSender(row: Notification): string | undefined {
	if (row.senderUserId && !row.senderUserId.startsWith('grp_')) return row.senderUserId;
	return row.link?.startsWith('user:') ? row.link.slice('user:'.length) || undefined : undefined;
}

/** The original hides Decline on answers, boops, messages and group, moderation, instance and economy notices. */
export function canDecline(row: Notification): boolean {
	return (
		row.type !== 'requestInviteResponse' &&
		row.type !== 'inviteResponse' &&
		row.type !== 'message' &&
		row.type !== 'boop' &&
		row.type !== 'groupChange' &&
		!row.type.includes('group.') &&
		!row.type.includes('moderation.') &&
		!row.type.includes('instance.') &&
		!row.link?.startsWith('economy.')
	);
}

const RESPONSE_ICONS: Record<string, typeof Check> = { check: Check, cancel: X, ban: Ban, 'bell-slash': BellOff };

export function responseIcon(row: Notification, response: NotificationResponse) {
	if (response.type === 'link') return LinkIcon;
	if (response.icon === 'reply') return row.type === 'boop' ? MessageCircle : Reply;
	return RESPONSE_ICONS[response.icon ?? ''] ?? Tag;
}

export const isNotificationExpired = (row: Notification, now = Date.now()) => row.hidden || (!!row.expiresAt && now >= Date.parse(row.expiresAt));

/** dayjs's fromNow(true), which the notification center shows: "a few seconds", "5 minutes", "a day". */
export const fromNow = (datetime: string | undefined, now = Date.now()): string => relativeTime(datetime, now, true);
