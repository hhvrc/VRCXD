import { beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';

// Upstream issues and PRs whose behaviour is what a component draws, as server renders.

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('#lib/api/client.js')>()), api: { get, post: vi.fn() } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const { default: Host } = await import('./fixtures/tooltip-render-host.svelte');
const { default: FriendItem } = await import('../components/sidebar/friend-item.svelte');
const { default: FriendLocationCard } = await import('../components/instance/friend-location-card.svelte');
const { default: IconFrame } = await import('../components/cosmetics/icon-frame.svelte');
const { default: ProfileEffect } = await import('../components/cosmetics/profile-effect.svelte');
const { recentActions } = await import('../api/recent-actions.svelte.js');
const { appearance } = await import('../settings/appearance.svelte.js');
const { default: AvatarInfo } = await import('../components/details/avatar-info.svelte');
const { default: FriendsPanel } = await import('../components/sidebar/friends-panel.svelte');
const { sidebarData } = await import('../people/sidebar-data.svelte.js');

type Friend = import('../api/types.js').Friend;

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;

const friend = (fields: Partial<Friend> = {}): Friend =>
	({ friendNumber: 1, friendsSince: '', userId: 'usr_a', displayName: 'Alice', trustLevel: '', state: 'online', status: 'active', location: 'private', ...fields }) as Friend;

beforeEach(() => {
	get.mockReset();
	get.mockResolvedValue([]);
});

// Whether someone was already invited took opening two menus per friend to find out.
describe('upstream #1920 #1944 the recent invite clock in the friends sidebar', () => {
	const clock = /lucide-clock/;

	test('a friend invited or asked for an invite just now has a clock by their name, others none', () => {
		recentActions.enabled = true;
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invites/usr_invited');
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invite-requests/usr_asked');
		expect(html(FriendItem, { friend: friend({ userId: 'usr_invited' }) })).toMatch(clock);
		expect(html(FriendItem, { friend: friend({ userId: 'usr_asked', nickname: 'Al' }) })).toMatch(clock);
		expect(html(FriendItem, { friend: friend({ userId: 'usr_other' }) })).not.toMatch(clock);
	});

	test('no clock with Recent Action Icon switched off', () => {
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invites/usr_invited');
		recentActions.enabled = false;
		expect(html(FriendItem, { friend: friend({ userId: 'usr_invited' }) })).not.toMatch(clock);
	});
});

// Friends active on the website looked offline on Friends Locations until their profile was opened.
describe('upstream #1732 an active friend on a Friends Locations card', () => {
	test('has the active dot of their status as the card is first drawn', () => {
		const card = (fields: Partial<Friend>) => html(FriendLocationCard, { friend: friend({ location: 'offline', ...fields }), showLocation: false });
		expect(card({ state: 'active', status: 'active' })).toMatch(/friend-card__dot--active(?!-)/);
		expect(card({ state: 'active', status: 'join me' })).toContain('friend-card__dot--active-joinme');
		expect(card({ state: 'offline', status: 'join me' })).toContain('friend-card__dot--offline');
	});
});

// Public and private avatars had locks that could not be told apart in a headset. Only your own
// upload has a lock now, so its presence carries the meaning and no colour does.
describe('upstream #1494 the avatar lock', () => {
	test('is drawn for the wearer’s own upload and for nothing else', () => {
		const avatar = (ownerId: string) => html(AvatarInfo, { imageUrl: 'https://img/avatar', userId: 'usr_a', ownerId, avatarName: 'Cat' });
		expect(avatar('usr_a')).toContain('lucide-lock');
		expect(avatar('usr_b')).toContain('Cat');
		expect(avatar('usr_b')).not.toContain('lucide-lock');
	});
});

// The Active section of the friends sidebar was the only one that started folded.
describe('upstream #1848 the Active friends section', () => {
	test('is open until it has been folded', () => {
		sidebarData.friends = [friend({ userId: 'usr_web', displayName: 'Webby', state: 'active' })];
		try {
			expect(html(FriendsPanel, {})).toContain('Webby');
		} finally {
			sidebarData.friends = [];
		}
	});
});

// The original's user dialog gained VRChat's Profile Effects and Icon Frames.
describe('upstream #1857 profile effects and icon frames', () => {
	const template = (id: string, url: string) => ({ id, assets: [{ type: 'base', url }] });

	test('a user’s effect and frame are drawn once VRChat’s templates are read, and only theirs', async () => {
		get.mockImplementation(async (path: string) =>
			path.endsWith('/iconFrame') ? [template('invt_frame', 'https://img/frame')] : path.endsWith('/profileEffect') ? [template('invt_effect', 'https://img/effect')] : []
		);
		appearance.displayVRCProfileCosmetics.value = true;
		const frame = () => html(IconFrame, { iconFrame: 'invt_frame' });
		const effect = () => html(ProfileEffect, { profileEffect: 'invt_effect' });
		frame();
		effect();
		await vi.waitFor(() => expect(frame()).toContain('frame'));
		await vi.waitFor(() => expect(effect()).toContain('<img'));
		expect(frame()).toContain('<img');
		expect(html(IconFrame, { iconFrame: 'invt_unknown' })).not.toContain('<img');
		expect(html(ProfileEffect, { profileEffect: null })).not.toContain('<img');

		appearance.displayVRCProfileCosmetics.value = false;
		expect(frame()).not.toContain('<img');
		expect(effect()).not.toContain('<img');
	});
});
