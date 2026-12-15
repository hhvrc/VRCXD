<script lang="ts" module>
	import LoadFallback from '#lib/components/details/load-fallback.svelte';
	import BioLink from '#lib/components/common/bio-link.svelte';
	// The original keeps the last tab across groups (groupDialog.lastActiveTab).
	let lastActiveTab = 'info';
</script>

<script lang="ts">
	import { openItem } from '#lib/helpers/open-item.svelte.js';
	import { RAIL, PANEL, HEADER_CARD, NONE, SECTION, SECTION_ROW, TAB_CONTENT, TAB_LIST, TAB_LIST_WRAP, TAB_TRIGGER } from '#lib/details.js';
	import { m } from '#lib/paraglide/messages.js';
	import { onItemChanged } from '#lib/api/live.svelte.js';
	import PreviousInstancesDialog from '#lib/components/instance/previous-instances-dialog.svelte';
	import { untrack } from 'svelte';
	import { Tabs as TabsPrimitive } from 'bits-ui';
	import Bell from '@lucide/svelte/icons/bell';
	import BellOff from '@lucide/svelte/icons/bell-off';
	import Bookmark from '@lucide/svelte/icons/bookmark';
	import BookmarkCheck from '@lucide/svelte/icons/bookmark-check';
	import Check from '@lucide/svelte/icons/check';
	import CheckCircle from '@lucide/svelte/icons/circle-check';
	import Eye from '@lucide/svelte/icons/eye';
	import ImageIcon from '@lucide/svelte/icons/image';
	import Info from '@lucide/svelte/icons/info';
	import MessageCircle from '@lucide/svelte/icons/message-circle';
	import MessageCircleOff from '@lucide/svelte/icons/message-circle-off';
	import MessageSquare from '@lucide/svelte/icons/message-square';
	import MoreHorizontal from '@lucide/svelte/icons/ellipsis';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import X from '@lucide/svelte/icons/x';
	import XCircle from '@lucide/svelte/icons/circle-x';
	import LineChart from '@lucide/svelte/icons/chart-line';
	import Settings from '@lucide/svelte/icons/settings';
	import Pencil from '@lucide/svelte/icons/pencil';
	import ArrowRightLeft from '@lucide/svelte/icons/arrow-right-left';
	import Ticket from '@lucide/svelte/icons/ticket';
	import CalendarPlus from '@lucide/svelte/icons/calendar-plus';
	import ShieldCheck from '@lucide/svelte/icons/shield-check';
	import { hasModerationPermission, showGroupMemberModeration } from '#lib/groups/group-moderation.svelte.js';
	import ActionDialogs from '#lib/components/dialogs/action-dialogs.svelte';
	import CopyIdRow from '#lib/components/details/copy-id-row.svelte';
	import InfoRow from '#lib/components/details/info-row.svelte';
	import JsonCard from '#lib/components/details/json-card.svelte';
	import SectionCard from '#lib/components/details/section-card.svelte';
	import ShareMenu from '#lib/components/details/share-menu.svelte';
	import DisplayName from '#lib/components/common/display-name.svelte';
	import GroupMembersTab from '#lib/components/group/group-members-tab.svelte';
	import GroupPostEditDialog from '#lib/components/group/group-post-edit-dialog.svelte';
	import GroupTransferDialog from '#lib/components/group/group-transfer-dialog.svelte';
	import GroupPhotosTab, { type GalleryImage } from '#lib/components/group/group-photos-tab.svelte';
	import GroupStoreTab from '#lib/components/group/group-store-tab.svelte';
	import GroupInfoTab from '#lib/components/group/group-info-tab.svelte';
	import GroupPostsTab from '#lib/components/group/group-posts-tab.svelte';
	import InviteGroupDialog from '#lib/components/invite/invite-group-dialog.svelte';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { formatDateFilter, timeAgo } from '#lib/helpers/format.js';
	import { GroupDetails } from '#lib/groups/group-details.svelte.js';
	import { canCancelGroupTransfer, groupChanges, groupEdit, groupEventEdit, groupEvents, hasGroupPermission, isSoleGroupOwner, type GroupPost } from '#lib/groups/group-dialog.svelte.js';
	import { languageClass } from '#lib/people/user-display.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's group dialog: GroupDialog.vue, its Info, Posts and Members tabs, and
	// useGroupDialogCommands.
	let { groupId }: { groupId: string } = $props();

	const owner = $derived(vrchatAuth.ownerUserId);
	const details = new GroupDetails(() => owner);
	const actions = details.actions;
	const group = $derived(details.group);
	const inGroup = $derived(details.inGroup);
	const isOwner = $derived(details.isOwner);
	const isBlocked = $derived(details.isBlocked);
	const myMember = $derived(group?.myMember ?? undefined);
	const memberRoles = $derived((group?.roles ?? []).filter((r) => myMember?.roleIds?.includes(r.id)));
	const languages = $derived((group?.languages ?? []).filter((key) => details.languageNames[key] !== undefined).map((key) => ({ key, value: details.languageNames[key]! })));
	const VISIBILITY: Record<string, () => string> = { visible: m.dialog_group_tags_everyone, friends: m.dialog_group_tags_friends, hidden: m.dialog_group_tags_hidden };
	const VISIBILITY_ACTIONS: [string, () => string][] = [['visible', m.dialog_group_actions_visibility_everyone], ['friends', m.dialog_group_actions_visibility_friends], ['hidden', m.dialog_group_actions_visibility_hidden]];
	const JOIN_STATES: Record<string, () => string> = { open: m.dialog_group_tags_open, request: m.dialog_group_tags_request, invite: m.dialog_group_tags_invite, closed: m.dialog_group_tags_closed };

	let refreshing = $state(false);
	let previousOpen = $state(false);
	let inviteOpen = $state(false);
	let bannerError = $state(false);
	let iconError = $state(false);
	let activeTab = $state(lastActiveTab);
	let postSearch = $state('');
	let memberSort = $state('joinedAt:desc');
	let memberFilter = $state<string | null>(null);
	let transferOpen = $state(false);
	let postEdit = $state<{ open: boolean; post?: GroupPost }>({ open: false });

	// A read that failed is said, not shown as nothing there. The posts say theirs in their tab.
	const failedParts = $derived.by((): [string, string][] => {
		const notes: Record<string, (error: string) => string> = {
			details: (error) => m.dialog_group_details_failed({ error }),
			friends: (error) => m.dialog_group_friends_failed({ error }),
			calendar: (error) => m.dialog_group_calendar_failed({ error })
		};
		return Object.entries(notes)
			.filter(([part]) => details.parts[part as keyof typeof details.parts] === 'failed')
			.map(([part, note]) => [part, note(details.errors[part as keyof typeof details.errors] ?? '')]);
	});

	async function refresh() {
		refreshing = true;
		await details.load(groupId);
		refreshing = false;
	}

	function selectTab(tab: string) {
		activeTab = tab;
		lastActiveTab = tab;
	}

	openItem(
		() => owner,
		() => groupId,
		(id) => {
			memberFilter = null;
			bannerError = iconError = false;
			details.open(id);
		}
	);

	// The original leaves the Store tab when the group has no store.
	$effect(() => {
		if (group && !group.storeId && activeTab === 'store') selectTab('info');
	});

	// A save in Edit Group (or the roles dialog) refreshes this group.
	$effect(() => {
		if (groupChanges.revision && groupChanges.groupId === groupId) untrack(() => details.load(groupId));
	});

	// groupEventRevision: an event saved or deleted anywhere refreshes the calendar.
	$effect(() => {
		if (groupEvents.revision) untrack(() => details.loadCalendar(groupId));
	});

	const canManagePosts = $derived(hasGroupPermission(group, 'group-announcement-manage'));
	const canManageCalendar = $derived(hasGroupPermission(group, 'group-calendar-manage'));

	$effect(() => onItemChanged('group', () => groupId, () => details.load(groupId)));
</script>

{#if !group}
	<LoadFallback error={details.loadError} id={groupId} {refreshing} label={m.dialog_group_actions_refresh()} onrefresh={refresh} />
{:else}
	<div class="flex min-h-0 min-w-0 flex-1 flex-row" data-slot="group-details">
		<div class={RAIL}>
			<div class={HEADER_CARD}>
				<div class="relative aspect-17/6">
					{#if group.bannerUrl && !bannerError}
						<ViewableImage src={group.bannerUrl} class="absolute inset-0" imageClass="block size-full object-cover" onerror={() => (bannerError = true)} />
					{/if}
					<div class="absolute bottom-0 left-3 z-10 size-24 translate-y-1/2 overflow-hidden rounded-lg" style="filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.95)) drop-shadow(0 0 4px rgb(0 0 0 / 0.75)) drop-shadow(0 2px 8px rgb(0 0 0 / 0.55));">
						{#if group.iconUrl && !iconError}
							<ViewableImage src={group.iconUrl} class="size-full" imageClass="size-full object-cover" onerror={() => (iconError = true)} />
						{:else}
							<div class="flex size-full items-center justify-center bg-accent text-muted-foreground"><ImageIcon /></div>
						{/if}
					</div>
				</div>
				<div class="mt-10 flex flex-col p-3">
					<div class="flex w-full max-w-full min-w-0 items-start justify-between gap-2">
						<div class="flex min-w-0 flex-1 flex-col">
							<button type="button" class="block min-w-0 cursor-pointer text-left font-bold" title={group.name || groupId} onclick={() => actions.copy(group?.name ?? '')}>
								<span class="flex min-w-0 items-center gap-1">
									{#if isOwner}<span class="shrink-0">👑</span>{/if}
									<span class="truncate">{group.name || groupId}</span>
								</span>
							</button>
							{#if group.ownerId}<DisplayName userId={group.ownerId} class="block min-w-0 truncate font-mono text-xs text-muted-foreground" />{/if}
						</div>
						<div class="ml-2 flex shrink-0 items-center justify-end gap-2">
							{#if inGroup && myMember}
								{#if myMember.isRepresenting}
									<Button class="rounded-lg" variant="secondary" size="icon" title={m.dialog_group_actions_unrepresent_tooltip()} aria-label={m.dialog_group_actions_unrepresent_tooltip()} disabled={actions.busy} onclick={() => details.setRepresenting(false)}><BookmarkCheck /></Button>
								{:else}
									<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_represent_tooltip()} aria-label={m.dialog_group_actions_represent_tooltip()} disabled={actions.busy || group.privacy === 'private'} onclick={() => details.setRepresenting(true)}><Bookmark /></Button>
								{/if}
							{:else if myMember?.membershipStatus === 'requested'}
								<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_cancel_join_request_tooltip()} aria-label={m.dialog_group_actions_cancel_join_request_tooltip()} disabled={actions.busy} onclick={() => details.cancelJoinRequest()}><X /></Button>
							{:else if myMember?.membershipStatus === 'invited'}
								<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_pending_request_tooltip()} aria-label={m.dialog_group_actions_pending_request_tooltip()} disabled={actions.busy} onclick={() => details.join()}><Check /></Button>
							{:else if group.joinState === 'request'}
								<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_request_join_tooltip()} aria-label={m.dialog_group_actions_request_join_tooltip()} disabled={actions.busy} onclick={() => details.join()}><MessageSquare /></Button>
							{:else if group.joinState === 'invite'}
								<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_invite_required_tooltip()} aria-label={m.dialog_group_actions_invite_required_tooltip()} disabled><MessageSquare /></Button>
							{:else if group.joinState === 'open'}
								<Button class="rounded-lg" variant="outline" size="icon" title={m.dialog_group_actions_join_group_tooltip()} aria-label={m.dialog_group_actions_join_group_tooltip()} disabled={actions.busy} onclick={() => details.join()}><Check /></Button>
							{/if}
							<DropdownMenu.Root>
								<DropdownMenu.Trigger>
									{#snippet child({ props })}
										<Button {...props} class="rounded-lg" variant={isBlocked ? 'destructive' : 'outline'} size="icon" aria-label={m.nav_tooltip_manage()}><MoreHorizontal /></Button>
									{/snippet}
								</DropdownMenu.Trigger>
								<DropdownMenu.Content class="w-auto whitespace-nowrap">
									<DropdownMenu.Item disabled={refreshing} onSelect={refresh}><RefreshCw class="size-4" /> {m.dialog_group_actions_refresh()}</DropdownMenu.Item>
									<ShareMenu kind="group" url={`https://vrc.group/${group.shortCode}.${group.discriminator}`} name={group.name} id={groupId} {actions} />
									{#if inGroup && !hasGroupPermission(group, 'group-roles-manage')}
										<DropdownMenu.Item onSelect={() => userDialog.openGroupRoles(groupId)}><ShieldCheck class="size-4" /> {m.dialog_group_actions_view_roles()}</DropdownMenu.Item>
									{/if}
									{#if hasModerationPermission(myMember?.permissions)}
										<DropdownMenu.Separator />
										{#if hasGroupPermission(group, 'group-data-manage')}
											<DropdownMenu.Item onSelect={() => group && groupEdit.showEdit(group)}><Pencil class="size-4" /> {m.dialog_group_edit_edit_header()}</DropdownMenu.Item>
										{/if}
										<DropdownMenu.Item onSelect={() => showGroupMemberModeration(groupId)}><Settings class="size-4" /> {m.dialog_group_actions_moderation_tools()}</DropdownMenu.Item>
										{#if hasGroupPermission(group, 'group-roles-manage')}
											<DropdownMenu.Item onSelect={() => userDialog.openGroupRoles(groupId)}><ShieldCheck class="size-4" /> {m.dialog_group_actions_manage_roles()}</DropdownMenu.Item>
										{/if}
										{#if hasGroupPermission(group, 'group-invites-manage')}
											<DropdownMenu.Item onSelect={() => (inviteOpen = true)}><MessageSquare class="size-4" /> {m.dialog_group_actions_invite_to_group()}</DropdownMenu.Item>
										{/if}
										{#if canManagePosts}
											<DropdownMenu.Item onSelect={() => (postEdit = { open: true })}><Ticket class="size-4" /> {m.dialog_group_actions_create_post()}</DropdownMenu.Item>
										{/if}
										{#if canManageCalendar}
											<DropdownMenu.Item onSelect={() => group && groupEventEdit.showCreate(group)}><CalendarPlus class="size-4" /> {m.dialog_group_actions_create_event()}</DropdownMenu.Item>
										{/if}
										{#if isOwner}
											<DropdownMenu.Item onSelect={() => (transferOpen = true)}><ArrowRightLeft class="size-4" /> {m.dialog_group_transfer_header()}</DropdownMenu.Item>
										{/if}
										{#if canCancelGroupTransfer(group, owner)}
											<DropdownMenu.Item onSelect={() => details.cancelTransfer()}><X class="size-4" /> {m.dialog_group_actions_cancel_transfer()}</DropdownMenu.Item>
										{/if}
									{/if}
									{#if inGroup}
										{#if myMember}
											<DropdownMenu.Separator />
											{#if myMember.isSubscribedToAnnouncements}
												<DropdownMenu.Item onSelect={() => details.setSubscribed(false)}><BellOff class="size-4" /> {m.dialog_group_actions_unsubscribe()}</DropdownMenu.Item>
											{:else}
												<DropdownMenu.Item onSelect={() => details.setSubscribed(true)}><Bell class="size-4" /> {m.dialog_group_actions_subscribe()}</DropdownMenu.Item>
											{/if}
											<!-- A membership without the field counts as subscribed, as in the original. -->
											{#if myMember.isSubscribedToEventAnnouncements ?? true}
												<DropdownMenu.Item onSelect={() => details.setEventAnnouncements(false)}><MessageCircleOff class="size-4" /> {m.dialog_group_actions_unsubscribe_event()}</DropdownMenu.Item>
											{:else}
												<DropdownMenu.Item onSelect={() => details.setEventAnnouncements(true)}><MessageCircle class="size-4" /> {m.dialog_group_actions_subscribe_event()}</DropdownMenu.Item>
											{/if}
											{#if group.privacy === 'default'}
												<DropdownMenu.Separator />
												{#each VISIBILITY_ACTIONS as [value, label] (value)}
													<DropdownMenu.Item onSelect={() => details.setVisibility(value)}>
														<Eye class="size-4" />
														{#if myMember.visibility === value}<Check class="size-4" />{/if}
														{label()}
													</DropdownMenu.Item>
												{/each}
											{/if}
											<DropdownMenu.Separator />
											<DropdownMenu.Item onSelect={() => (previousOpen = true)}><LineChart class="size-4" /> {m.dialog_user_actions_show_previous_instances()}</DropdownMenu.Item>
											<DropdownMenu.Item variant="destructive" onSelect={() => details.leave()}><Trash2 class="size-4" /> {isSoleGroupOwner(group, owner) ? m.dialog_group_actions_delete() : m.dialog_group_actions_leave()}</DropdownMenu.Item>
										{/if}
									{:else}
										<DropdownMenu.Separator />
										<DropdownMenu.Item onSelect={() => (previousOpen = true)}><LineChart class="size-4" /> {m.dialog_user_actions_show_previous_instances()}</DropdownMenu.Item>
										<DropdownMenu.Separator />
										{#if isBlocked}
											<DropdownMenu.Item variant="destructive" onSelect={() => details.unblock()}><CheckCircle class="size-4" /> {m.dialog_group_actions_unblock()}</DropdownMenu.Item>
										{:else}
											<DropdownMenu.Item onSelect={() => details.block()}><XCircle class="size-4" /> {m.dialog_group_actions_block()}</DropdownMenu.Item>
										{/if}
									{/if}
								</DropdownMenu.Content>
							</DropdownMenu.Root>
						</div>
					</div>
					<div class="mt-2 flex flex-col gap-1">
						{#if languages.length}
							<div class="flex flex-wrap gap-1">
								{#each languages as item (item.key)}
									<Badge variant="outline" class="inline-flex h-5 items-center gap-1 px-1.5 text-2xs leading-none">
										<span class={['flags inline-block shrink-0 self-center', languageClass(item.key)]}></span>
										<span class="inline-flex items-center leading-none">{item.value} ({item.key})</span>
									</Badge>
								{/each}
							</div>
						{/if}
						<div class="flex flex-wrap gap-1">
							{#if group.isVerified}<Badge variant="outline">{m.dialog_group_tags_verified()}</Badge>{/if}
							{#if group.privacy === 'private'}<Badge variant="outline">{m.dialog_group_tags_private()}</Badge>{/if}
							{#if group.privacy === 'default'}<Badge variant="outline">{m.dialog_group_tags_public()}</Badge>{/if}
							{#if group.joinState && JOIN_STATES[group.joinState]}<Badge variant="outline">{JOIN_STATES[group.joinState]!()}</Badge>{/if}
							{#if inGroup}<Badge variant="outline">{m.dialog_group_tags_joined()}</Badge>{/if}
							{#if myMember?.bannedAt}<Badge variant="outline">{m.dialog_group_tags_banned()}</Badge>{/if}
						</div>
					</div>
					{#if actions.error}
						<p class="mt-2 text-xs text-destructive">{actions.error}</p>
					{/if}
					{#each failedParts as [part, text] (part)}
						<p class="mt-2 text-xs text-destructive">{text}</p>
					{/each}
				</div>
			</div>

			<div class="mt-2.5 flex flex-col gap-2.5">
				<SectionCard title={m.dialog_group_info_header()}>
					<div class="flex flex-col gap-1.5">
						<InfoRow label={m.dialog_group_info_short_code()} value={`${group.shortCode}.${group.discriminator}`} />
						<InfoRow label={m.dialog_group_info_members()} value={String(group.memberCount ?? '')} />
						<InfoRow label={m.dialog_group_info_online_members()} value={String(group.onlineMemberCount ?? '')} />
						<InfoRow label={m.dialog_group_info_created()} value={timeAgo(group.createdAt)} title={formatDateFilter(group.createdAt, 'long')} />
						{#if group.links?.length}
							<div class="flex items-start justify-between gap-2 text-xs">
								<span class="shrink-0 text-muted-foreground">{m.dialog_group_info_links()}</span>
								<div class="flex gap-1">
									{#each group.links as link, index (`${link}:${index}`)}
										{#if link}
											<BioLink {link} />
										{/if}
									{/each}
								</div>
							</div>
						{/if}
						<CopyIdRow label={m.dialog_group_info_id()} oncopy={() => actions.copy(groupId)} />
					</div>
				</SectionCard>
				<div class={PANEL}>
					<div class={SECTION_ROW}>
						<span class="inline-flex items-center gap-1 {SECTION}">{m.dialog_user_info_vrcx_info()} <span title={m.dialog_user_info_vrcx_info_tooltip()}><Info class="size-3 shrink-0" /></span></span>
					</div>
					<div class="flex flex-col gap-1.5">
						<InfoRow label={m.dialog_group_info_last_visited()} value={timeAgo(details.lastVisit)} title={formatDateFilter(details.lastVisit, 'long')} />
						<button type="button" class="cursor-pointer text-left hover:text-foreground" title={m.dialog_user_info_open_previous_instance()} onclick={() => (previousOpen = true)}>
							<InfoRow label={m.dialog_user_info_join_count()} value={details.joinCount ? String(details.joinCount) : NONE} />
						</button>
					</div>
				</div>
				{#if inGroup && myMember}
					<SectionCard title={m.dialog_group_info_member_info()}>
						<div class="flex flex-col gap-1.5">
							<InfoRow label={m.dialog_group_info_visibility()} value={VISIBILITY[myMember.visibility ?? '']?.() ?? ''} />
							<button type="button" class="cursor-pointer text-left" title={formatDateFilter(myMember.joinedAt, 'long')} onclick={() => (previousOpen = true)}>
								<InfoRow label={m.dialog_group_info_joined_at()} value={timeAgo(myMember.joinedAt)} />
							</button>
							<div class="flex items-start justify-between gap-2 text-xs">
								<span class="shrink-0 text-muted-foreground">{m.dialog_group_info_roles()}</span>
								{#if memberRoles.length === 0}
									<span class="text-right text-muted-foreground">{NONE}</span>
								{:else}
									<span class="text-right text-muted-foreground">
										{#each memberRoles as role, index (role.id)}
											<Tooltip.Root>
												<Tooltip.Trigger>{role.name}{index < memberRoles.length - 1 ? ', ' : ''}</Tooltip.Trigger>
												<Tooltip.Content side="right" class="text-left">
													<span>{m.dialog_group_info_role()} {role.name}</span><br />
													<span>{m.dialog_group_info_role_description()} {role.description}</span><br />
													{#if role.updatedAt}<span>{m.dialog_group_info_role_updated_at()} {formatDateFilter(role.updatedAt, 'long')}</span>{:else}<span>{m.dialog_group_info_role_created_at()} {formatDateFilter(role.createdAt, 'long')}</span>{/if}<br />
													<span>{m.dialog_group_info_role_permissions()}</span><br />
													{#each role.permissions ?? [] as permission (permission)}<span>{permission}</span><br />{/each}
												</Tooltip.Content>
											</Tooltip.Root>
										{/each}
									</span>
								{/if}
							</div>
						</div>
					</SectionCard>
				{/if}
			</div>
		</div>

		<div class="flex min-h-0 min-w-0 flex-1 flex-col pl-4">
			<TabsPrimitive.Root bind:value={() => activeTab, selectTab} class="flex min-h-0 w-full min-w-0 flex-1 flex-col">
				<div class={TAB_LIST_WRAP}>
					<TabsPrimitive.List class={TAB_LIST}>
						<TabsPrimitive.Trigger value="info" class={TAB_TRIGGER}>{m.dialog_group_info_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="posts" class={TAB_TRIGGER}>{m.dialog_group_posts_header()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="members" class={TAB_TRIGGER}>{m.dialog_group_info_members()}</TabsPrimitive.Trigger>
						<TabsPrimitive.Trigger value="photos" class={TAB_TRIGGER}>{m.dialog_group_gallery_header()}</TabsPrimitive.Trigger>
						{#if group.storeId}<TabsPrimitive.Trigger value="store" class={TAB_TRIGGER}>{m.dialog_group_store_header()}</TabsPrimitive.Trigger>{/if}
						<TabsPrimitive.Trigger value="json" class={TAB_TRIGGER}>{m.dialog_group_json_header()}</TabsPrimitive.Trigger>
					</TabsPrimitive.List>
				</div>

				<TabsPrimitive.Content value="info" class={TAB_CONTENT}>
					<GroupInfoTab {group} {groupId} rooms={details.rooms} friends={details.friends} posts={details.posts} calendar={details.calendar} {canManagePosts} {canManageCalendar} onfollow={(event) => details.followEvent(event)} onedit={(post) => (postEdit = { open: true, post })} ondelete={(post) => details.deletePost(post)} />
				</TabsPrimitive.Content>

				<TabsPrimitive.Content value="posts" class={TAB_CONTENT}>
					<GroupPostsTab {group} posts={details.posts} postsError={details.postsError} bind:search={postSearch} {canManagePosts} onedit={(post) => (postEdit = { open: true, post })} ondelete={(post) => details.deletePost(post)} />
				</TabsPrimitive.Content>

				<TabsPrimitive.Content value="members" class={TAB_CONTENT}>
					<GroupMembersTab {group} {inGroup} bind:sort={memberSort} bind:filter={memberFilter} bind:members={details.members} />
				</TabsPrimitive.Content>

				<TabsPrimitive.Content value="photos" class={TAB_CONTENT}>
					<GroupPhotosTab bind:groupRef={() => group!, (next) => (details.group = next)} bind:images={details.galleryImages} />
				</TabsPrimitive.Content>

				{#if group.storeId}
					<TabsPrimitive.Content value="store" class={TAB_CONTENT}>
						<GroupStoreTab {groupId} storeId={group.storeId} />
					</TabsPrimitive.Content>
				{/if}

				<TabsPrimitive.Content value="json" class={TAB_CONTENT}>
					<JsonCard value={{ group, posts: details.posts, instances: details.rooms, members: details.members, galleries: details.galleryImages, calendar: details.calendar }} fileName={groupId} download={group} onrefresh={refresh} />
				</TabsPrimitive.Content>
			</TabsPrimitive.Root>
		</div>
	</div>

	<PreviousInstancesDialog bind:open={previousOpen} kind="group" id={groupId} name={group?.name} />
	<InviteGroupDialog bind:open={inviteOpen} {groupId} />
	<GroupTransferDialog bind:open={transferOpen} {groupId} groupName={group.name} ownerId={group.ownerId} ontransferred={() => details.load(groupId)} />
	<GroupPostEditDialog bind:open={postEdit.open} {groupId} roles={group.roles ?? []} post={postEdit.post} onsaved={(post) => details.postSaved(post)} />
	<ActionDialogs bind:confirming={actions.confirming} bind:prompting={actions.prompting} busy={actions.busy} />
{/if}
