<script lang="ts">
	import Icon from '#lib/components/common/icon.svelte';
	import LoadFallback from '#lib/components/details/load-fallback.svelte';
	import { openItem } from '#lib/helpers/open-item.svelte.js';
	import { SMALL_DIALOG } from '#lib/styles.js';
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import ShieldCheck from '@lucide/svelte/icons/shield-check';
	import ShieldAlert from '@lucide/svelte/icons/shield-alert';
	import ChevronDown from '@lucide/svelte/icons/chevron-down';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { avatarInfoImage, trustInfo } from '#lib/people/user-display.js';
	import IconFrame from '#lib/components/cosmetics/icon-frame.svelte';
	import NameplateEffect from '#lib/components/cosmetics/nameplate-effect.svelte';
	import ProfileEffect from '#lib/components/cosmetics/profile-effect.svelte';
	import { onItemChanged } from '#lib/api/live.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { showsMutualFriends } from '#lib/people/mutual-friends.js';
	import { recentActions } from '#lib/api/recent-actions.svelte.js';
	import Clock from '@lucide/svelte/icons/clock';
	import PreviousInstancesDialog from '#lib/components/instance/previous-instances-dialog.svelte';
	import FavoriteButton from '#lib/components/favorites/favorite-button.svelte';
	import ActionDialogs from '#lib/components/dialogs/action-dialogs.svelte';
	import AvatarInfo from '#lib/components/details/avatar-info.svelte';
	import Info from '@lucide/svelte/icons/info';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { NONE, TAB_CONTENT, TAB_LIST, TAB_LIST_WRAP, TAB_TRIGGER, PANEL, PROFILE_SECTION, TITLE_BUTTON } from '#lib/details.js';
	import { Tabs as TabsPrimitive } from 'bits-ui';
	import { badgeTitle, profileBadges } from '#lib/people/user-badges.js';
	import PlatformBadge from '#lib/components/common/platform-badge.svelte';
	import Check from '@lucide/svelte/icons/check';
	import Hand from '@lucide/svelte/icons/hand';
	import History from '@lucide/svelte/icons/history';
	import IdCard from '@lucide/svelte/icons/id-card';
	import ImageIcon from '@lucide/svelte/icons/image';
	import MessageCircle from '@lucide/svelte/icons/message-circle';
	import MessageSquare from '@lucide/svelte/icons/message-square';
	import MoreHorizontal from '@lucide/svelte/icons/ellipsis';
	import Pencil from '@lucide/svelte/icons/pencil';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Send from '@lucide/svelte/icons/send';
	import Share2 from '@lucide/svelte/icons/share-2';
	import Shield from '@lucide/svelte/icons/shield';
	import UserIcon from '@lucide/svelte/icons/user';
	import UserMinus from '@lucide/svelte/icons/user-minus';
	import UserPlus from '@lucide/svelte/icons/user-plus';
	import Users from '@lucide/svelte/icons/users';
	import Network from '@lucide/svelte/icons/network';
	import Flag from '@lucide/svelte/icons/flag';
	import InviteGroupDialog from '#lib/components/invite/invite-group-dialog.svelte';
	import UserInfoTab from '#lib/components/details/user/user-info-tab.svelte';
	import UserListTab from '#lib/components/details/user/user-list-tab.svelte';
	import UserFavoriteWorldsTab from '#lib/components/details/user/user-favorite-worlds-tab.svelte';
	import UserHistoryTab from '#lib/components/details/user/user-history-tab.svelte';
	import UserJsonTab from '#lib/components/details/user/user-json-tab.svelte';
	import { UserDetails } from '#lib/people/user-details.svelte.js';
	import { UserTabs } from '#lib/components/details/user/user-tabs.svelte.js';
	import ModerateGroupDialog from '#lib/components/dialogs/moderate-group-dialog.svelte';
	import Settings from '@lucide/svelte/icons/settings';
	import ModerationReportDialog, { type ReportTarget } from '#lib/components/dialogs/moderation-report-dialog.svelte';
	import VolumeX from '@lucide/svelte/icons/volume-x';
	import XCircle from '@lucide/svelte/icons/circle-x';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Popover from '#lib/components/ui/popover/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import { imageSrc, groupHref, vrchatUrl } from '#lib/api/links.js';
	import { formatDateFilter, replaceBioSymbols } from '#lib/helpers/format.js';
	import { statusClass, statusLabel as statusText } from '#lib/people/user-status.js';
	import BadgeCheck from '@lucide/svelte/icons/badge-check';
	import { credits, refreshCredits } from '#lib/content/credits.svelte.js';
	import BoopDialog from '#lib/components/invite/boop-dialog.svelte';
	import InviteMessageDialog from '#lib/components/invite/invite-message-dialog.svelte';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { DEFAULT_PROFILE_THEME, profileTheme, type PublicProfile } from '#lib/settings/profile-theme.js';
	import { editProfile } from '#lib/content/edit-profile.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { announceUserDialog, customTag } from '#lib/people/custom-tags.svelte.js';
	import { tagStyle } from '#lib/people/custom-tags.js';
	import { agentCan } from '#lib/agent/desktop.svelte.js';
	import { AVATAR_HIDE, AVATAR_SHOW } from '#lib/agent/agent.js';

	// The original's user dialog (UserDialog.vue and its tabs), class for class: a summary column
	// with the image on top, and underlined tabs beside it. Used by the pop-up and by /user.
	let { userId }: { userId: string } = $props();

	// The original's getUserStatusText: anything else reads as Offline.
	const PADDED_TAB = `${TAB_CONTENT} pt-2`;

	let activeTab = $state('info');
	let refreshing = $state(false);
	let bannerError = $state(false);
	let iconError = $state(false);
	let boopOpen = $state(false);
	let reporting = $state<ReportTarget | undefined>();
	let invitingToGroup = $state<string | undefined>();
	let moderatingInGroup = $state<string | undefined>();
	let inviteMessageOpen = $state(false);
	let requestMessageOpen = $state(false);
	let previousOpen = $state(false);

	// The load, the commands and a status per part are the module's; this renders them. Opening a user
	// loads its groups tab, as the original's showUserDialog does.
	const details = new UserDetails(
		() => vrchatAuth.ownerUserId,
		() => tabs.loadTab('groups')
	);
	const actions = details.actions;
	// The list, favorite worlds and bio state the tabs share. It outlives the shown user.
	const tabs = new UserTabs({ userId: () => userId, activeTab: () => activeTab, friendNumbers: () => details.friendNumbers, actions });
	const user = $derived(details.user);
	const history = $derived(details.history);
	const friend = $derived(details.friend);
	const relationship = $derived(details.relationship);
	const isSelf = $derived(userId === vrchatAuth.ownerUserId);
	const isFriend = $derived(details.isFriend);
	const note = $derived(details.note);
	const memo = $derived(details.memo);
	const canInvite = $derived(details.canInvite);
	const mutualCounts = $derived(details.mutualCounts);
	const iconAvatar = $derived(details.iconAvatar);
	const localAvatar = $derived(details.localAvatar);
	// The original shows the public profile's badges: the live one once loaded, the stored copy until then.
	const badges = $derived(profileBadges(userDialog.profileOf(userId)?.badges, user?.badges));

	const bannerUrl = $derived(user?.profilePicOverride || user?.currentAvatarImageUrl || user?.currentAvatarThumbnailImageUrl);
	const iconUrl = $derived(user?.iconUrl || user?.userIcon || user?.profilePicOverride || user?.currentAvatarThumbnailImageUrl || user?.currentAvatarImageUrl);
	const avatarUrl = $derived(avatarInfoImage(isSelf, user?.currentAvatarImageUrl, iconAvatar?.url, !!iconAvatar?.lookup.ownerId));
	const platform = $derived(user?.platform || user?.lastPlatform);
	// The original's $customTag: what a program on the PC pipe tagged this user with.
	const tag = $derived(vrchatAuth.ownerUserId ? customTag(vrchatAuth.ownerUserId, userId) : undefined);
	// The original's getUserStateText: online shows the status, active and offline add it in brackets.
	const stateText = $derived.by(() => {
		if (!user) return '';
		if (user.state !== 'active' && user.state !== 'offline') return statusText(user.status);
		const state = user.state === 'active' ? m.dialog_user_status_active() : m.dialog_user_status_offline();
		return user.status && user.status !== 'active' ? `${state} (${statusText(user.status)})` : state;
	});
	// The original's $isModerator: a developer type, or the admin_moderator tag.
	const isModerator = $derived(!!user && ((!!user.developerType && user.developerType !== 'none') || user.tags.includes('admin_moderator')));
	const dotClass = $derived(!user ? '' : user.state === 'offline' ? '' : user.state === 'active' ? (user.status === 'active' ? 'active' : `active-${statusClass(user.status)}`) : statusClass(user.status));
	// Turning one on is destructive and not offered against moderators, as in the original.
	const MODERATIONS = [
		{ type: 'block', on: m.dialog_user_actions_moderation_block, off: m.dialog_user_actions_moderation_unblock },
		{ type: 'mute', on: m.dialog_user_actions_moderation_mute, off: m.dialog_user_actions_moderation_unmute },
		{ type: 'muteChat', on: m.dialog_user_actions_moderation_disable_chatbox, off: m.dialog_user_actions_moderation_enable_chatbox },
		{ type: 'interactOff', on: m.dialog_user_actions_moderation_disable_avatar_interaction, off: m.dialog_user_actions_moderation_enable_avatar_interaction }
	];

	// A read that failed is said, not shown as nothing there. The user's own failure is the load error.
	const failedParts = $derived.by((): [string, string][] => {
		const notes: Record<string, (error: string) => string> = {
			history: (error) => m.dialog_user_history_failed({ error }),
			friends: (error) => m.dialog_user_friends_failed({ error }),
			moderations: (error) => m.dialog_user_moderations_failed({ error }),
			relationship: (error) => m.dialog_user_relationship_failed({ error }),
			self: (error) => m.dialog_user_self_failed({ error }),
			memo: (error) => m.dialog_user_memo_failed({ error }),
			profile: (error) => m.dialog_user_profile_failed({ error }),
			together: (error) => m.dialog_user_together_failed({ error }),
			mutuals: (error) => m.dialog_user_mutuals_failed({ error }),
			instance: (error) => m.dialog_user_instance_failed({ error }),
			world: (error) => m.dialog_user_world_failed({ error }),
			iconAvatar: (error) => m.dialog_user_icon_avatar_failed({ error }),
			local: (error) => m.dialog_user_local_failed({ error })
		};
		return Object.entries(notes)
			.filter(([part]) => details.parts[part as keyof typeof details.parts] === 'failed')
			.map(([part, note]) => [part, note(details.errors[part as keyof typeof details.errors] ?? '')]);
	});

	// VRChat Profile Themes: the user's icon, button and subtext colours, made readable on this theme.
	const theme = $derived(appearance.displayVRCProfileThemes.value ? profileTheme(userDialog.profileOf(userId), appearance.isDarkMode) : DEFAULT_PROFILE_THEME);
	const iconStyle = $derived(`color: ${theme.iconColor === DEFAULT_PROFILE_THEME.iconColor ? 'var(--foreground)' : theme.iconColor}`);
	const mutualsShown = $derived(showsMutualFriends(userId, vrchatAuth.ownerUserId, sidebarData.me));

	async function refresh() {
		refreshing = true;
		try {
			await details.refresh();
		} finally {
			refreshing = false;
		}
	}

	openItem(
		() => vrchatAuth.ownerUserId,
		() => userId,
		(id) => {
			activeTab = 'info';
			tabs.reset();
			bannerError = false;
			iconError = false;
			details.open(id);
		}
	);

	// The original's onTabActivated: the own Info tab reads the balance once.
	$effect(() => {
		if (isSelf && activeTab === 'info' && !credits.has(userId)) untrack(() => refreshCredits(userId));
	});
	$effect(() => onItemChanged('user', () => userId, () => details.load(userId)));
	// The original's updateUserDialogProfile after a profile save.
	$effect(() =>
		editProfile.onSaved(() => {
			if (isSelf) details.load(userId, true);
		})
	);
</script>

{#if !vrchatAuth.ownerUserId}
	<p class="p-1.5 text-sm text-muted-foreground">{m.dialog_user_login()}</p>
{:else if !userId}
	<p class="p-1.5 text-sm text-muted-foreground">No user selected: open one from the friend list, player list or search.</p>
{:else if !user}
	<LoadFallback error={details.loadError} id={userId} {refreshing} label={refreshing ? 'Fetching…' : m.common_actions_refresh()} onrefresh={refresh} />
{:else}
	<div class="flex min-h-0 min-w-0 flex-1 flex-row" data-slot="user-details" style="--profile-subtext: {theme.subtextColor}; --profile-icon: {theme.iconColor}">
		<div class="w-77 flex-none overflow-y-auto">
			<div class="relative flex flex-col overflow-hidden rounded-t-[15px] rounded-b-lg bg-(--profile-card)">
				<ProfileEffect profileEffect={user.profileEffect} class="z-1" />
				<div class="relative aspect-17/6">
					{#if bannerUrl && !bannerError}
						<ViewableImage src={bannerUrl} class="absolute inset-0" imageClass="block size-full object-cover" onerror={() => (bannerError = true)} />
					{:else}
						<div class="absolute inset-0 bg-muted"></div>
					{/if}
					<div class="absolute right-2.5 bottom-0 z-30 flex translate-y-1/2 gap-1.5 pt-10">
						{#if details.hasModeration('block')}<span title="Blocked"><XCircle class="h-6 w-6 text-red-400" /></span>{/if}
						{#if details.hasModeration('mute')}<span title="Muted"><VolumeX class="h-6 w-6 text-red-400" /></span>{/if}
						{#if details.hasModeration('muteChat')}<span title="Chatbox disabled"><MessageCircle class="h-6 w-6 text-red-400" /></span>{/if}
						{#if details.avatarHidden}<span title="Avatar hidden"><UserIcon class="h-6 w-6 text-red-400" /></span>{/if}
						{#if details.hasModeration('interactOff')}<span title="Avatar interaction disabled"><Hand class="h-6 w-6 text-red-400" /></span>{/if}
					</div>
					<div class="absolute bottom-0 left-3 z-20 size-24 translate-y-1/2">
						<div class="size-full overflow-hidden rounded-full" style="filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.95)) drop-shadow(0 0 4px rgb(0 0 0 / 0.75)) drop-shadow(0 2px 8px rgb(0 0 0 / 0.55));">
							{#if iconUrl && !iconError}
								<ViewableImage src={iconUrl} class="size-full" imageClass="size-full object-cover" onerror={() => (iconError = true)} />
							{:else}
								<div class="flex size-full items-center justify-center bg-accent text-muted-foreground"><ImageIcon /></div>
							{/if}
						</div>
						<IconFrame iconFrame={user.iconFrame} class="z-2" />
					</div>
				</div>

				<NameplateEffect nameplateEffect={user.nameplateEffect} />

				<div class="relative isolate z-40 flex flex-col gap-2 px-3 pt-15 pb-3">
					<div class="flex items-center gap-1.5">
						<div class="min-w-0 flex-1">
							<div class="flex flex-wrap items-center gap-x-1 leading-snug">
								{#if history?.displayNames.length}
									<Tooltip.Root>
										<Tooltip.Trigger aria-label={m.dialog_user_previous_display_names()}><ChevronDown class="inline-block size-4" /></Tooltip.Trigger>
										<Tooltip.Content side="bottom">
											<span>{m.dialog_user_previous_display_names()}</span>
											{#each history.displayNames as change, index (`${change.changedAt}:${index}`)}
												<div><span>{change.previousDisplayName}</span> &horbar; {formatDateFilter(change.changedAt, 'long')}</div>
											{/each}
										</Tooltip.Content>
									</Tooltip.Root>
								{/if}
								<button type="button" class={TITLE_BUTTON} title={user.displayName} onclick={() => actions.copy(user?.displayName ?? '', m.message_user_display_name_copied())}>
									{user.displayName || userId}
								</button>
								{#if userDialog.profileOf(userId)?.isEconomyCreator}
									<span title={m.dialog_user_info_economy_creator()}><BadgeCheck class="size-3.5 text-[#3b82f6]" /></span>
								{/if}
								{#if user.pronouns}
									<span class="h-0 basis-full"></span>
									<span class="font-mono text-xs text-muted-foreground">{replaceBioSymbols(user.pronouns)}</span>
								{/if}
							</div>
						</div>
						<FavoriteButton type="friend" targetId={userId} onlyIfFavorite={isSelf || !isFriend} class="flex-none border-muted-foreground/30!" {theme} />
						<DropdownMenu.Root>
							<DropdownMenu.Trigger>
								{#snippet child({ props })}
									<Button {...props} variant="outline" size="icon" class="ml-2 flex-none rounded-lg border-muted-foreground/30!" style={iconStyle} aria-label={m.nav_tooltip_manage()}>
										<MoreHorizontal />
									</Button>
								{/snippet}
							</DropdownMenu.Trigger>
							<DropdownMenu.Content class="w-auto whitespace-nowrap">
								<DropdownMenu.Item disabled={refreshing} onSelect={refresh}><RefreshCw class="size-4" /> {m.dialog_user_actions_refresh()}</DropdownMenu.Item>
								<DropdownMenu.Sub>
									<DropdownMenu.SubTrigger><Share2 class="size-4" /> {m.dialog_user_actions_share()}</DropdownMenu.SubTrigger>
									<DropdownMenu.SubContent class="w-auto whitespace-nowrap">
										<DropdownMenu.Item onSelect={() => actions.copy(vrchatUrl('user', userId), m.message_user_url_copied())}>{m.dialog_user_info_copy_url()}</DropdownMenu.Item>
										<DropdownMenu.Item onSelect={() => actions.copy(user?.displayName ?? '', m.message_user_display_name_copied())}>{m.dialog_user_info_copy_display_name()}</DropdownMenu.Item>
										<DropdownMenu.Item onSelect={() => actions.copy(userId, m.message_user_id_copied())}>{m.dialog_user_info_copy_id()}</DropdownMenu.Item>
									</DropdownMenu.SubContent>
								</DropdownMenu.Sub>
								{#if isSelf}
									<DropdownMenu.Item onSelect={() => editProfile.show()}><Pencil class="size-4" /> {m.dialog_user_actions_edit_profile()}</DropdownMenu.Item>
									{#if sidebarData.me?.fallbackAvatar}
										<DropdownMenu.Item onSelect={() => sidebarData.me?.fallbackAvatar && userDialog.openAvatar(sidebarData.me.fallbackAvatar)}><UserIcon class="size-4" /> {m.dialog_user_actions_show_fallback_avatar()}</DropdownMenu.Item>
									{/if}
								{:else}
									<DropdownMenu.Separator />
									{#if isFriend}
										<DropdownMenu.Item onSelect={() => details.requestInviteNow()}><Send class="size-4" /> {m.dialog_user_actions_request_invite()}{#if recentActions.isRecent(userId, 'Request Invite')}<DropdownMenu.Shortcut><Clock class="size-3.5 text-muted-foreground" /></DropdownMenu.Shortcut>{/if}</DropdownMenu.Item>
										<DropdownMenu.Item onSelect={() => (requestMessageOpen = true)}><Send class="size-4" /> {m.dialog_user_actions_request_invite_with_message()}{#if recentActions.isRecent(userId, 'Request Invite Message', 'Request Invite Photo')}<DropdownMenu.Shortcut><Clock class="size-3.5 text-muted-foreground" /></DropdownMenu.Shortcut>{/if}</DropdownMenu.Item>
										{#if canInvite}
											<DropdownMenu.Item onSelect={() => details.invite()}><MessageSquare class="size-4" /> {m.dialog_user_actions_invite()}{#if recentActions.isRecent(userId, 'Invite')}<DropdownMenu.Shortcut><Clock class="size-3.5 text-muted-foreground" /></DropdownMenu.Shortcut>{/if}</DropdownMenu.Item>
											<DropdownMenu.Item onSelect={() => (inviteMessageOpen = true)}><MessageSquare class="size-4" /> {m.dialog_user_actions_invite_with_message()}{#if recentActions.isRecent(userId, 'Invite Message', 'Invite Photo')}<DropdownMenu.Shortcut><Clock class="size-3.5 text-muted-foreground" /></DropdownMenu.Shortcut>{/if}</DropdownMenu.Item>
										{/if}
										<DropdownMenu.Item disabled={!sidebarData.me?.isBoopingEnabled} onSelect={() => (boopOpen = true)}><Hand class="size-4" /> {m.dialog_user_actions_send_boop()}</DropdownMenu.Item>
									{:else if relationship?.incomingRequest}
										<DropdownMenu.Item onSelect={() => details.confirmFriendAction(m.dialog_user_actions_accept_friend_request(), 'accept')}><Check class="size-4" /> {m.dialog_user_actions_accept_friend_request()}</DropdownMenu.Item>
										<DropdownMenu.Item onSelect={() => details.confirmFriendAction(m.dialog_user_actions_decline_friend_request(), 'decline')}><XCircle class="size-4" /> {m.dialog_user_actions_decline_friend_request()}</DropdownMenu.Item>
									{:else if relationship?.outgoingRequest}
										<DropdownMenu.Item onSelect={() => details.confirmFriendAction(m.dialog_user_actions_cancel_friend_request(), 'cancel')}><XCircle class="size-4" /> {m.dialog_user_actions_cancel_friend_request()}</DropdownMenu.Item>
									{:else}
										<DropdownMenu.Item onSelect={() => details.confirmFriendAction(m.dialog_user_actions_send_friend_request(), 'send')}><UserPlus class="size-4" /> {m.dialog_user_actions_send_friend_request()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Item onSelect={() => details.editNoteAndMemo()}><Pencil class="size-4" /> {m.dialog_user_actions_edit_note_memo()}</DropdownMenu.Item>
									<DropdownMenu.Separator />
									<DropdownMenu.Sub>
										<DropdownMenu.SubTrigger><Shield class="size-4" /> {m.nav_tooltip_moderation()}</DropdownMenu.SubTrigger>
										<DropdownMenu.SubContent class="w-auto whitespace-nowrap">
											<DropdownMenu.Item disabled={isModerator} onSelect={() => (reporting = { type: 'user', contentId: userId, contentName: user?.displayName })}><Flag class="size-4" /> {m.dialog_user_actions_report_user()}</DropdownMenu.Item>
											<DropdownMenu.Separator />
											{#each MODERATIONS as moderation (moderation.type)}
												{@const on = details.hasModeration(moderation.type)}
												{@const label = (on ? moderation.off : moderation.on)()}
												<DropdownMenu.Item disabled={!on && isModerator} onSelect={() => details.moderate(moderation.type, label, on)}>{label}</DropdownMenu.Item>
											{/each}
											{#if agentCan('local_moderations')}
												<DropdownMenu.Item onSelect={() => details.setLocalAvatar(AVATAR_SHOW)}><UserIcon class="size-4" />{#if localAvatar === AVATAR_SHOW}<Check class="size-4" />{/if} {m.dialog_user_actions_moderation_show_avatar()}</DropdownMenu.Item>
												<DropdownMenu.Item onSelect={() => details.setLocalAvatar(AVATAR_HIDE)}><UserIcon class="size-4" />{#if localAvatar === AVATAR_HIDE}<Check class="size-4" />{/if} {m.dialog_user_actions_moderation_hide_avatar()}</DropdownMenu.Item>
											{/if}
										</DropdownMenu.SubContent>
									</DropdownMenu.Sub>
									<DropdownMenu.Separator />
									<DropdownMenu.Item onSelect={() => (invitingToGroup = userId)}><MessageSquare class="size-4" /> {m.dialog_user_actions_invite_to_group()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => (moderatingInGroup = userId)}><Settings class="size-4" /> {m.dialog_user_actions_group_moderation()}</DropdownMenu.Item>
									<DropdownMenu.Separator />
									{#if user.currentAvatarThumbnailImageUrl}
										<!-- The original's Show Avatar Author (upstream issues 15 and 109): the avatar, or failing that its author. -->
										<DropdownMenu.Item onSelect={() => details.showAvatarAuthor()}><UserIcon class="size-4" /> {m.dialog_user_actions_show_avatar_author()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Item onSelect={() => (previousOpen = true)}><History class="size-4" /> {m.dialog_user_actions_show_previous_instances()}</DropdownMenu.Item>
									{#if isFriend}
										<DropdownMenu.Separator />
										<DropdownMenu.Item variant="destructive" onSelect={() => details.confirmUnfriend()}><UserMinus class="size-4" /> {m.dialog_user_actions_unfriend()}</DropdownMenu.Item>
									{/if}
								{/if}
							</DropdownMenu.Content>
						</DropdownMenu.Root>
					</div>

					<!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events -->
					<div class={['flex items-center gap-1.5 text-xs text-muted-foreground', isSelf && 'cursor-pointer hover:text-foreground']} onclick={() => isSelf && editProfile.show()}>
						<i class="x-user-status mt-0.5 flex-none {dotClass}" title={stateText}></i>
						<div class="min-w-0">
							{#if user.statusDescription}
								<span class="block wrap-anywhere">{user.statusDescription}</span>
							{:else}
								<span class="block wrap-anywhere">{stateText}</span>
							{/if}
						</div>
					</div>

					<div class="flex flex-wrap gap-1 text-2xs">
						<Badge variant="outline" class={['name h-5 px-1.5 text-2xs leading-none', trustInfo(user.tags, user.developerType).className]} title={m.dialog_user_tags_trust_level()}><Shield class="h-2.5 w-2.5" /> {user.trustLevel}</Badge>
						{#if isSelf && sidebarData.me?.accountStanding}
							{@const good = sidebarData.me.accountStanding === 'good'}
							<Badge variant="outline" class={['h-5 px-1.5 text-2xs leading-none capitalize', good ? 'border-green-500! text-green-500' : 'border-red-500! text-red-500']} title={m.dialog_user_tags_account_standing()}>
								{#if good}<ShieldCheck class="h-2.5 w-2.5" />{:else}<ShieldAlert class="h-2.5 w-2.5" />{/if}
								{sidebarData.me.accountStanding}
							</Badge>
						{/if}
						{#if user.ageVerified && user.ageVerificationStatus}
							<Badge variant="outline" class="h-5 border-[#3b82f6]! px-1.5 text-2xs leading-none text-[#3b82f6]" title={m.dialog_user_tags_age_verified()}><IdCard class="h-2.5 w-2.5" />{#if user.ageVerificationStatus === '18+'} 18+{/if}</Badge>
						{/if}
						{#if friend}
							<Badge variant="outline" class="h-5 border-amber-400! px-1.5 text-2xs leading-none text-amber-400" title={m.dialog_user_tags_friend_number()}><UserPlus class="h-2.5 w-2.5" /> {friend.friendNumber || ''}</Badge>
						{/if}
						{#if mutualCounts?.friends}
							<Badge variant="outline" class="h-5 border-zinc-500/50! px-1.5 text-2xs leading-none" title={m.dialog_user_tags_mutual_friends()}><Users class="h-2.5 w-2.5" /> {mutualCounts.friends}</Badge>
						{/if}
						{#if mutualCounts?.groups}
							<Badge variant="outline" class="h-5 border-zinc-500/50! px-1.5 text-2xs leading-none" title={m.dialog_user_tags_mutual_groups()}><Network class="h-2.5 w-2.5" /> {mutualCounts.groups}</Badge>
						{/if}
						{#if user.discordId}
							<a href={`discord://-/users/${encodeURIComponent(user.discordId)}`} title={m.dialog_user_tags_open_in_discord()}>
								<Badge variant="outline" class="h-5 cursor-pointer border-[#7289da]! px-1.5 text-2xs leading-none text-[#7289da]">
									<Icon name="ri-discord-line" class="inline-flex h-2.5 w-2.5 items-center justify-center text-3xs leading-none before:block before:leading-none" /> {m.dialog_user_tags_discord()}
								</Badge>
							</a>
						{/if}
						{#if user.tags.includes('system_troll')}
							<Badge variant="outline" class="x-tag-troll h-5 px-1.5 text-2xs leading-none">{m.view_settings_appearance_user_colors_trust_levels_nuisance()}</Badge>
						{:else if user.tags.includes('system_probable_troll')}
							<Badge variant="outline" class="x-tag-troll h-5 px-1.5 text-2xs leading-none">{m.view_favorite_avatars_almost_nuisance()}</Badge>
						{/if}
						{#if isModerator}
							<Badge variant="outline" class="x-tag-vip h-5 px-1.5 text-2xs leading-none">{m.dialog_user_tags_vrchat_team()}</Badge>
						{/if}
						{#if platform === 'standalonewindows' || platform === 'android' || platform === 'ios'}
							<PlatformBadge {platform} labelled class="h-5 px-1.5 text-2xs" iconClass="h-3 w-3" />
						{/if}
						{#if tag}
							<Badge variant="outline" class="name h-5 px-1.5 text-2xs leading-none" style={tagStyle(tag)}>{tag.tag}</Badge>
						{/if}
					</div>
					{#if badges.length}
						<div class="flex flex-wrap gap-1.5">
							{#each badges as badge (badge.badgeId)}
								<Popover.Root>
									<Popover.Trigger title={badgeTitle(badge)}>
										<img src={imageSrc(badge.badgeImageUrl)} alt={badge.badgeName} loading="lazy" class={['size-7.5 cursor-pointer rounded-sm object-cover hover:grayscale-0', badge.hidden && 'grayscale']} />
									</Popover.Trigger>
									<Popover.Content side="right" class="w-75 text-sm">
										<ViewableImage src={badge.badgeImageUrl} imageClass="max-h-full max-w-full" />
										<div class="mt-1 flex flex-col wrap-normal">
											<span>{badge.badgeName}</span>
											<span class="text-xs text-muted-foreground">{badge.badgeDescription}</span>
											{#if badge.assignedAt}
												<span class="font-mono text-xs text-muted-foreground">{m.dialog_user_badges_assigned()}: {formatDateFilter(badge.assignedAt, 'long')}</span>
											{/if}
											{#if isSelf}
												<label class="mt-1.5 inline-flex items-center gap-2">
													<Checkbox checked={!!badge.hidden} onCheckedChange={(hidden) => details.updateBadge(badge, { hidden })} />
													<span>{m.dialog_user_badges_hidden()}</span>
												</label>
												<label class="mt-1 inline-flex items-center gap-2">
													<Checkbox checked={badge.showcased} onCheckedChange={(showcased) => details.updateBadge(badge, { showcased })} />
													<span>{m.dialog_user_badges_showcased()}</span>
												</label>
											{/if}
										</div>
									</Popover.Content>
								</Popover.Root>
							{/each}
						</div>
					{/if}
					{#if actions.error}
						<p class="text-xs text-destructive">{actions.error}</p>
					{/if}
					{#each failedParts as [part, text] (part)}
						<p class="text-xs text-destructive">{text}</p>
					{/each}
				</div>
			</div>

			<div class="mt-2 flex flex-col {PANEL}">
				<div class="{PROFILE_SECTION} mb-2 flex items-center gap-1 border-b border-muted-foreground/20 pb-2">
					{m.dialog_user_info_avatar_info()}
					<!-- The original's hint beside the heading when there is no avatar to show. -->
					{#if !avatarUrl}<span title={m.dialog_user_info_icon_hides_avatar()}><Info class="h-3 w-3 shrink-0" /></span>{/if}
				</div>
				<div class="flex justify-between gap-2 text-xs">
					{#if avatarUrl}
						{#if isSelf}
							<AvatarInfo imageUrl={avatarUrl} {userId} resolve />
						{:else}
							<AvatarInfo imageUrl={avatarUrl} {userId} ownerId={iconAvatar?.lookup.ownerId} avatarName={iconAvatar?.lookup.avatarName} />
						{/if}
						<ViewableImage src={isSelf ? user.currentAvatarThumbnailImageUrl || avatarUrl : avatarUrl} full={avatarUrl} class="flex-none" imageClass="h-12 w-16 rounded-lg object-cover" />
					{:else}
						<div class="text-xs text-muted-foreground">{NONE}</div>
					{/if}
				</div>
			</div>

			<div class="mt-2 flex flex-col {PANEL}">
				<div class="{PROFILE_SECTION} mb-2 border-b border-muted-foreground/20 pb-2">{m.dialog_user_info_represented_group()}</div>
				{#if tabs.represented}
					<div class="flex items-center gap-2.5">
						<div class="min-w-0 flex-1">
							<div class="truncate text-xs font-medium">
								{#if tabs.represented.ownerId === userId}<span class="mr-1">👑</span>{/if}<a class="hover:underline" href={groupHref(tabs.represented.groupId)}>{tabs.represented.name}</a>
							</div>
							<div class="text-xs text-muted-foreground">({tabs.represented.memberCount})</div>
						</div>
						<Avatar.Root class="size-10! flex-none rounded-lg!">
							<Avatar.Image src={imageSrc(tabs.represented.iconUrl) ?? undefined} />
							<Avatar.Fallback class="rounded-lg!"><ImageIcon class="size-4 text-muted-foreground" /></Avatar.Fallback>
						</Avatar.Root>
					</div>
					{#if tabs.represented.bannerUrl}
						<div class="mt-2">
							<img class="aspect-6/1 h-[80px] w-full rounded-lg object-cover" src={imageSrc(tabs.represented.bannerUrl)} alt="" loading="lazy" />
						</div>
					{/if}
				{:else}
					<div class="text-xs text-muted-foreground">{NONE}</div>
				{/if}
			</div>
		</div>

		<div class="flex min-h-0 min-w-0 flex-1 flex-col pl-2">
			<TabsPrimitive.Root bind:value={activeTab} onValueChange={(tab) => { tabs.tabFilter = ''; tabs.loadTab(tab); if (tab === 'favorite-worlds') tabs.loadFavorites(); }} class="flex min-h-0 w-full min-w-0 flex-1 flex-col">
				<div class={TAB_LIST_WRAP}>
					<TabsPrimitive.List class={TAB_LIST}>
						<TabsPrimitive.Trigger value="info" class={TAB_TRIGGER}>{m.dialog_user_info_header()}</TabsPrimitive.Trigger>
						{#if mutualsShown}
							<TabsPrimitive.Trigger value="mutuals" class={TAB_TRIGGER}>{m.dialog_user_tags_mutual_friends()}</TabsPrimitive.Trigger>
						{/if}
						<TabsPrimitive.Trigger value="groups" class={TAB_TRIGGER}>{m.dialog_user_groups_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="worlds" class={TAB_TRIGGER}>{m.dialog_user_worlds_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="favorite-worlds" class={TAB_TRIGGER}>{m.dialog_user_favorite_worlds_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="avatars" class={TAB_TRIGGER}>{m.dialog_user_avatars_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="activity" class={TAB_TRIGGER}>{m.dialog_user_activity_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="json" class={TAB_TRIGGER}>{m.dialog_user_json_header()}</TabsPrimitive.Trigger>
					</TabsPrimitive.List>
				</div>

				<TabsPrimitive.Content value="info" class={PADDED_TAB}>
					<UserInfoTab {user} {userId} {isSelf} instance={details.instance} worldThumbnail={details.worldThumbnail} {note} {memo} {friend} together={details.together} {actions} {iconStyle} {tabs} onprevious={() => (previousOpen = true)} oneditnote={() => details.editNoteAndMemo()} onresethome={() => details.resetHome()} />
				</TabsPrimitive.Content>

				{#each ['mutuals', 'groups', 'worlds', 'avatars'] as tab (tab)}
					<TabsPrimitive.Content value={tab} class={PADDED_TAB}>
						<UserListTab {tab} {tabs} {isSelf} />
					</TabsPrimitive.Content>
				{/each}

				<TabsPrimitive.Content value="favorite-worlds" class={PADDED_TAB}>
					<UserFavoriteWorldsTab {tabs} />
				</TabsPrimitive.Content>

				<TabsPrimitive.Content value="activity" class={PADDED_TAB}>
					<UserHistoryTab {userId} active={activeTab === 'activity'} {history} />
				</TabsPrimitive.Content>

				<TabsPrimitive.Content value="json" class={PADDED_TAB}>
					<UserJsonTab {user} {userId} {isSelf} onrefresh={() => details.load(userId)} />
				</TabsPrimitive.Content>
			</TabsPrimitive.Root>
		</div>
	</div>

	<Dialog.Root bind:open={details.editingMemo}>
		<Dialog.Content class={SMALL_DIALOG} showCloseButton={false}>
			<Dialog.Header><Dialog.Title>{m.dialog_user_note_memo_header()}</Dialog.Title></Dialog.Header>
			<!-- Each field follows its User Dialog setting, but with both hidden the dialog shows both. -->
			{@const bothHidden = appearance.hideUserNotes.value && appearance.hideUserMemos.value}
			{#if !appearance.hideUserNotes.value || bothHidden}
				<span class="text-sm">{m.dialog_user_info_note()}</span>
				<textarea
					rows="6"
					maxlength="256"
					bind:value={details.draftNote}
					placeholder={m.dialog_user_info_note_placeholder()}
					class="w-full resize-none rounded-md border border-input bg-transparent p-2 text-xs outline-none focus-visible:ring-1 focus-visible:ring-ring"
				></textarea>
				<span class="-mt-3 text-right text-xs text-muted-foreground">{details.draftNote.length}/256</span>
			{/if}
			{#if !appearance.hideUserMemos.value || bothHidden}
				<span class="text-sm">{m.dialog_user_info_memo()}</span>
				<textarea
					rows="6"
					bind:value={details.draftMemo}
					placeholder={m.dialog_user_info_memo_placeholder()}
					class="w-full resize-none rounded-md border border-input bg-transparent p-2 text-xs outline-none focus-visible:ring-1 focus-visible:ring-ring"
				></textarea>
			{/if}
			{#if actions.error}<p class="text-xs text-destructive">{actions.error}</p>{/if}
			<Dialog.Footer>
				<Button variant="secondary" class="mr-2" onclick={() => (details.editingMemo = false)}>{m.dialog_user_note_memo_cancel()}</Button>
				<Button disabled={details.saving === 'memo'} onclick={() => details.saveNoteAndMemo()}>{m.dialog_user_note_memo_confirm()}</Button>
			</Dialog.Footer>
		</Dialog.Content>
	</Dialog.Root>

	<PreviousInstancesDialog bind:open={previousOpen} kind="user" id={userId} name={user?.displayName} />
	<ActionDialogs bind:confirming={actions.confirming} bind:prompting={actions.prompting} busy={actions.busy} />

	<InviteMessageDialog bind:open={inviteMessageOpen} type="message" send={(slot, photo) => details.sendInvite(slot, photo)} />
	<InviteMessageDialog bind:open={requestMessageOpen} type="request" send={(slot, photo) => details.sendRequestInvite(slot, photo)} />
	<ModerationReportDialog bind:target={reporting} />
	<InviteGroupDialog bind:userId={invitingToGroup} userName={user?.displayName} />
	<ModerateGroupDialog bind:userId={moderatingInGroup} userName={user?.displayName} />
	<BoopDialog bind:open={boopOpen} name={user.displayName} onsend={(emoji) => details.boop(emoji)} />

{/if}
