import { describe, expect, test } from 'vitest';
import type { Notification } from '../api/types.js';
import { NOTIFICATION_FILTER_TYPES, NOTIFICATION_LABELS, asksBeforeResponding, boopSender, boopView, canOpenModeration, detailsOf, notificationCategory, notificationGroupId, notificationLabel, respondQuestion, stillOffers, webLink } from '../notifications/notification-meta.js';

const row = (fields: Partial<Notification>): Notification => ({ id: 'not_1', version: 1, type: 'message', message: '', seen: false, hidden: false, createdAt: '', ...fields });

// The original's getNotificationCategory.
describe('notification category', () => {
	test('no type is other', () => {
		expect(notificationCategory('')).toBe('other');
		expect(notificationCategory(undefined)).toBe('other');
	});

	test('friend requests, invites and boops are friend notifications', () => {
		for (const type of ['friendRequest', 'ignoredFriendRequest', 'invite', 'requestInvite', 'inviteResponse', 'requestInviteResponse', 'boop']) expect(notificationCategory(type)).toBe('friend');
	});

	test('group changes and event announcements are group notifications', () => {
		expect(notificationCategory('groupChange')).toBe('group');
		expect(notificationCategory('event.announcement')).toBe('group');
	});

	test('group. and moderation. types are group notifications', () => {
		for (const type of ['group.announcement', 'group.invite', 'group.transfer', 'moderation.warning']) expect(notificationCategory(type)).toBe('group');
	});

	test('anything else is other', () => {
		for (const type of ['OnPlayerJoined', 'GPS', 'VideoPlay']) expect(notificationCategory(type)).toBe('other');
	});
});

// The original's parseNotificationDetails.
describe('notification details', () => {
	test('object details are used as they are', () => {
		const details = { worldId: 'wrld_123' };
		expect(detailsOf(row({ details }))).toBe(details);
	});

	test('JSON string details are parsed', () => {
		expect(detailsOf(row({ details: '{"worldId":"wrld_123"}' }))).toEqual({ worldId: 'wrld_123' });
		expect(detailsOf(row({ details: '{}' }))).toEqual({});
	});

	test('details that are not JSON are empty', () => {
		expect(detailsOf(row({ details: 'not json' }))).toEqual({});
	});

	test('a JSON array is parsed like any other JSON', () => {
		expect(detailsOf(row({ details: '[1,2]' }))).toEqual([1, 2]);
	});

	test('no details are empty', () => {
		expect(detailsOf(row({ details: null }))).toEqual({});
		expect(detailsOf(row({ details: undefined }))).toEqual({});
	});
});

// The original's applyBoopLegacyHandling.
describe('boops', () => {
	test('other notifications are not boops', () => {
		expect(boopView(row({ type: 'friendRequest', title: 'Hello' }))).toBeUndefined();
	});

	test('a boop without a title keeps its message', () => {
		expect(boopView(row({ type: 'boop', title: '', message: 'existing' }))).toBeUndefined();
	});

	test('a default emoji boop is its title and the emoji name', () => {
		expect(boopView(row({ type: 'boop', title: 'Boop!', details: { emojiId: 'default_wave', emojiVersion: '1' } }))).toEqual({ text: 'Boop! wave' });
	});

	test('a custom emoji boop shows the emoji file', () => {
		expect(boopView(row({ type: 'boop', title: 'Boop!', details: { emojiId: 'emj_123', emojiVersion: '5' } }))).toEqual({ text: 'Boop!', imageUrl: 'https://api.vrchat.cloud/api/1/file/emj_123/5' });
	});
});

// A join request notification could only be answered from the group's own moderation tool, which
// took several clicks to reach. It now has an Open moderation button.
describe('upstream #1963 open moderation on a join request', () => {
	test('the group is the sender when the sender is a group', () => {
		expect(notificationGroupId(row({ type: 'group.joinRequest', senderUserId: 'grp_1', details: { groupId: 'grp_other' } }))).toBe('grp_1');
	});

	test('otherwise it is the group the details name, parsed when they are a string', () => {
		expect(notificationGroupId(row({ type: 'group.joinRequest', senderUserId: 'usr_asking', details: { groupId: 'grp_2' } }))).toBe('grp_2');
		expect(notificationGroupId(row({ type: 'group.joinRequest', details: '{"groupId":"grp_3"}' }))).toBe('grp_3');
	});

	test('a notification that names no group has none', () => {
		expect(notificationGroupId(row({ type: 'group.joinRequest', senderUserId: 'usr_asking' }))).toBe('');
		expect(notificationGroupId(row({ type: 'group.joinRequest', details: 'not json' }))).toBe('');
	});

	test('only a join request for a known group gets the button', () => {
		expect(canOpenModeration(row({ type: 'group.joinRequest', senderUserId: 'grp_1' }))).toBe(true);
		expect(canOpenModeration(row({ type: 'group.joinRequest', senderUserId: 'usr_asking' }))).toBe(false);
		expect(canOpenModeration(row({ type: 'group.invite', senderUserId: 'grp_1' }))).toBe(false);
		expect(canOpenModeration(row({ type: 'group.announcement', senderUserId: 'grp_1' }))).toBe(false);
	});
});

// The original's view.notification.filters names, read from the messages when shown.
describe('notification labels', () => {
	test('each type reads its filter name', () => {
		expect(notificationLabel('friendRequest')).toBe('Friend Request');
		expect(notificationLabel('group.joinRequest')).toBe('Group Join Request');
		expect(notificationLabel('moderation.contentrestriction')).toBe('Moderation Content Restriction');
		expect(notificationLabel('twitchdrop.fulfilled')).toBe('Twitch Drop Fulfilled');
		expect(Object.keys(NOTIFICATION_LABELS)).toHaveLength(30);
		for (const label of Object.values(NOTIFICATION_LABELS)) expect(label).toBeTruthy();
	});

	// A Hype Train's reward notification was not recognised.
	test("upstream #1975 the page's type filter offers the original's types, each with its name, hypetrain.reward last (upstream 94025319)", () => {
		expect(NOTIFICATION_FILTER_TYPES.at(-1)).toBe('hypetrain.reward');
		expect(notificationLabel('hypetrain.reward')).toBe('Hype Train Reward');
		for (const type of NOTIFICATION_FILTER_TYPES) expect(NOTIFICATION_LABELS[type]).toBeTruthy();
	});

	// Notifications about a gifted VRC+ showed a translation key for a name.
	test('upstream #1537 no notification type ever reads as a translation key', () => {
		expect(notificationLabel('economy.alert')).toBe('Economy Alert');
		for (const type of [...Object.keys(NOTIFICATION_LABELS), 'economy.received.gift', 'vrcplus.gift', 'localNotifs']) {
			expect(notificationLabel(type)).not.toMatch(/view[._]notification|filters[._]/);
			expect(notificationLabel(type)).toBeTruthy();
		}
	});

	test('an unknown type shows itself', () => {
		expect(notificationLabel('something.new')).toBe('something.new');
	});
});

describe('answers and links that need care', () => {
	const answer = (type: string, icon = 'check') => ({ type, icon, text: type, data: 'x' });

	test('group transfers, moderation notices and blocks ask first; other answers do not', () => {
		expect(asksBeforeResponding(row({ type: 'group.transfer' }), answer('accept'))).toBe(true);
		expect(asksBeforeResponding(row({ type: 'moderation.warning.group' }), answer('accept'))).toBe(true);
		expect(asksBeforeResponding(row({ type: 'group.joinRequest' }), answer('block', 'ban'))).toBe(true);
		expect(asksBeforeResponding(row({ type: 'group.joinRequest' }), answer('accept'))).toBe(false);
		expect(asksBeforeResponding(row({ type: 'group.announcement' }), answer('unsubscribe', 'bell-slash'))).toBe(false);
	});

	test('the question names the answer and what it answers', () => {
		const text = respondQuestion(row({ type: 'group.transfer', title: 'Take over Example', message: 'Example is yours' }), answer('accept'));
		expect(text).toBe('Answer this notification (Group Transfer) with "accept" on VRChat?\n\nTake over Example\nExample is yours');
	});

	test('a row that closed, or whose answer changed, no longer offers it', () => {
		const open = row({ type: 'group.transfer', responses: [answer('accept')] });
		expect(stillOffers(open, answer('accept'))).toBe(true);
		expect(stillOffers({ ...open, hidden: true }, answer('accept'))).toBe(false);
		expect(stillOffers({ ...open, responses: [{ ...answer('accept'), data: 'other' }] }, answer('accept'))).toBe(false);
	});

	test('only web addresses open outside the app', () => {
		expect(webLink('https://example.com/a')).toBe('https://example.com/a');
		for (const link of ['javascript:alert(1)', 'httpx://example.com', 'http://', 'vrchat://launch', 'group:grp_1', '', null]) expect(webLink(link)).toBeUndefined();
	});

	test('a boop is answered to its sender, or to the user it links to', () => {
		expect(boopSender(row({ type: 'boop', senderUserId: 'usr_a', link: 'user:usr_b' }))).toBe('usr_a');
		expect(boopSender(row({ type: 'boop', link: 'user:usr_b' }))).toBe('usr_b');
		expect(boopSender(row({ type: 'boop', senderUserId: 'grp_a' }))).toBeUndefined();
	});
});
