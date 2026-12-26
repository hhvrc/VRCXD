<script lang="ts">
	import { untrack } from 'svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { goto } from '$app/navigation';
	import Ban from '@lucide/svelte/icons/ban';
	import Bell from '@lucide/svelte/icons/bell';
	import CalendarDays from '@lucide/svelte/icons/calendar-days';
	import Check from '@lucide/svelte/icons/check';
	import Mail from '@lucide/svelte/icons/mail';
	import MessageCircle from '@lucide/svelte/icons/message-circle';
	import Send from '@lucide/svelte/icons/send';
	import ShieldUser from '@lucide/svelte/icons/shield-user';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import UserPlus from '@lucide/svelte/icons/user-plus';
	import Users from '@lucide/svelte/icons/users';
	import X from '@lucide/svelte/icons/x';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { openExternalLink } from '#lib/nav/external-link.svelte.js';
	import BoopDialog from '#lib/components/invite/boop-dialog.svelte';
	import InviteResponseDialog from '#lib/components/invite/invite-response-dialog.svelte';
	import Location from '#lib/components/instance/location.svelte';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import { Separator } from '#lib/components/ui/separator/index.js';
	import * as Sheet from '#lib/components/ui/sheet/index.js';
	import * as Tabs from '#lib/components/ui/tabs/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { ApiError } from '#lib/api/client.js';
	import { groupHref, iconSrc } from '#lib/api/links.js';
	import type { Notification } from '#lib/api/types.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { canInvite } from '#lib/instances/instance-launch.svelte.js';
	import { desktop } from '#lib/agent/desktop.svelte.js';
	import { notificationCenter } from '#lib/notifications/notification-center.svelte.js';
	import { FRIEND_NOTIFICATION_TYPES, asksBeforeResponding, canDecline, canOpenModeration, detailsOf, fromNow, isNotificationExpired, linkHref, notificationGroupId, notificationLabel, respondAction, respondQuestion, responseIcon, stillOffers, webLink, type NotificationResponse } from '#lib/notifications/notification-meta.js';
	import { acceptNotification, boopBack, deleteNotification, hideNotification, inviteAndHide, invitePlace, once, respondToNotification } from '#lib/notifications/notifications-api.js';
	import { showGroupMemberModeration } from '#lib/groups/group-moderation.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { shiftKey } from '#lib/settings/table-settings.svelte.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's NotificationCenterSheet, NotificationList and NotificationItem.
	type Category = 'friend' | 'group' | 'other';
	const TYPE_ICONS: Record<string, typeof Bell> = {
		friendRequest: UserPlus,
		ignoredFriendRequest: UserPlus,
		invite: Send,
		requestInvite: Send,
		inviteResponse: Send,
		requestInviteResponse: Send,
		boop: MessageCircle,
		message: Mail
	};

	let tab = $state<Category>('friend');
	let confirming = $state<Confirming | undefined>();
	let inviteTarget = $state<Notification | undefined>();
	let requestTarget = $state<Notification | undefined>();
	let boopFor = $state<Notification | undefined>();
	let boopOpen = $state(false);
	let error = $state('');

	const account = $derived(vrchatAuth.ownerUserId);
	$effect(() => {
		if (!account) return;
		return () => {
			confirming = undefined;
			inviteTarget = undefined;
			requestTarget = undefined;
			boopFor = undefined;
			boopOpen = false;
			error = '';
		};
	});
	const center = notificationCenter;
	const location = $derived(sidebarData.currentLocation);
	const canSendInvite = $derived(!!location && desktop.gameRunning && canInvite(location, account, location));
	const lists = $derived({
		friend: { unseen: center.unseenIn('friend'), recent: center.recentIn('friend') },
		group: { unseen: center.unseenIn('group'), recent: center.recentIn('group') },
		other: { unseen: center.unseenIn('other'), recent: center.recentIn('other') }
	});

	// Opening picks the first tab with something new; whatever was shown is marked seen on leaving it.
	let wasOpen = false;
	$effect(() => {
		const open = center.open;
		if (open && !wasOpen) {
			// The rows are the topic's and already current; read outside the effect, so a notification
			// arriving while the sheet is open does not switch the tab.
			tab = untrack(() => (center.unseenIn('friend').length ? 'friend' : center.unseenIn('group').length ? 'group' : center.unseenIn('other').length ? 'other' : 'friend'));
		} else if (!open && wasOpen) untrack(() => center.flushSeen());
		wasOpen = open;
		if (open) {
			center.now = Date.now();
			const clock = setInterval(() => (center.now = Date.now()), 1000);
			return () => clearInterval(clock);
		}
	});
	$effect(() => {
		if (center.open) center.shown(lists[tab].unseen);
	});

	const isGroupNotice = (n: Notification) => n.type.startsWith('group.') || n.type === 'groupChange';
	const senderName = (n: Notification) => n.title || n.senderDisplayName || detailsOf(n).groupName || '';
	const message = (n: Notification) => {
		const d = detailsOf(n);
		return n.message || d.inviteMessage || d.requestMessage || d.responseMessage || d.worldName || '';
	};

	function imageOf(n: Notification): string | null {
		const d = detailsOf(n);
		if (n.senderUserId?.startsWith('grp_') || isGroupNotice(n)) return d.imageUrl || n.imageUrl || null;
		const friend = sidebarData.friends.find((f) => f.userId === n.senderUserId);
		return friend?.thumbnailImageUrl ?? null;
	}

	/** The original's Open moderation on a join request: the group's tool on Invites > Join. */
	function openModeration(n: Notification) {
		center.open = false;
		showGroupMemberModeration(notificationGroupId(n), '', 'join');
	}

	function openSender(n: Notification) {
		const sender = n.senderUserId ?? '';
		if (sender.startsWith('grp_') || isGroupNotice(n)) {
			const groupId = sender.startsWith('grp_') ? sender : detailsOf(n).groupId;
			if (groupId) {
				center.open = false;
				goto(groupHref(groupId));
				return;
			}
		}
		if (sender) {
			userDialog.open(sender);
			return;
		}
		const href = linkHref(n.link);
		if (href) {
			center.open = false;
			goto(href);
		} else openLink(n.link);
	}

	function openLink(link: string | null | undefined) {
		const url = webLink(link);
		if (url) openExternalLink(url);
	}

	/** Runs an action on the row as it is now: it may have been answered elsewhere while a dialog was open. */
	async function act(n: Notification, work: (current: Notification) => Promise<unknown>) {
		confirming = undefined;
		const owner = account;
		try {
			await once(n, () => work(center.allRows.find((r) => r.id === n.id) ?? n));
			if (owner === account) error = '';
		} catch (err) {
			if (owner === account) error = ApiError.from(err).message;
		}
		// What the action changed comes back as the topic's delta.
	}

	const accept = (n: Notification) => (confirming = { get description() { return m.confirm_accept_friend_request(); }, run: () => act(n, acceptNotification) });
	const decline = (n: Notification) => (confirming = { get description() { return m.confirm_decline_type({ type: n.type }); }, run: () => act(n, hideNotification) });
	const removeLog = (n: Notification) => (confirming = { get description() { return m.confirm_delete_type({ type: n.type }); }, run: () => act(n, deleteNotification) });
	const sendInvite = (n: Notification) => {
		// Where you were asked about is where the invite goes, or nowhere.
		const asked = location;
		if (!asked) return;
		confirming = {
			get description() { return m.confirm_send_invite() + '\n\n' + invitePlace(asked); },
			run: () => act(n, (current) => inviteAndHide(current, asked, () => canSendInvite && location === asked))
		};
	};

	function respond(n: Notification, response: NotificationResponse) {
		const action = respondAction(n, response);
		if (action.kind === 'navigate') {
			center.open = false;
			goto(action.href);
		} else if (action.kind === 'external') openLink(action.link);
		else if (action.kind === 'boop') {
			boopFor = n;
			boopOpen = true;
		} else {
			const run = () => act(n, async (current) => {
				if (!stillOffers(current, response)) throw new Error(m.dialog_info_push_expired());
				await respondToNotification(current, response);
			});
			if (asksBeforeResponding(n, response)) confirming = { get description() { return respondQuestion(n, response); }, destructive: responseIcon(n, response) === Ban, run };
			else void run();
		}
	}

	function viewMore() {
		center.open = false;
		goto('/notification');
	}
</script>

{#snippet action(label: string, run: () => void, Icon: typeof Bell, danger = false)}
	<Tooltip.Root>
		<Tooltip.Trigger>
			{#snippet child({ props })}
				<button
					{...props}
					type="button"
					aria-label={label}
					class={['inline-flex size-5 cursor-pointer items-center justify-center rounded text-muted-foreground hover:bg-muted', danger ? 'hover:text-destructive' : 'hover:text-foreground']}
					onclick={(e) => {
						e.stopPropagation();
						run();
					}}><Icon class="size-3" /></button
				>
			{/snippet}
		</Tooltip.Trigger>
		<Tooltip.Content side="top">{label}</Tooltip.Content>
	</Tooltip.Root>
{/snippet}

{#snippet avatar(n: Notification, size: string, rounded = 'rounded-full')}
	{@const Icon = TYPE_ICONS[n.type] ?? (isGroupNotice(n) ? Users : Bell)}
	<Avatar.Root class={[size, rounded]}>
		{#if imageOf(n)}<Avatar.Image src={iconSrc(imageOf(n))} class="object-cover" />{/if}
		<Avatar.Fallback class={['text-muted-foreground', rounded]}><Icon class="size-4" /></Avatar.Fallback>
	</Avatar.Root>
{/snippet}

{#snippet item(n: Notification)}
	{@const d = detailsOf(n)}
	{@const expired = isNotificationExpired(n, center.now)}
	{@const created = n.createdAt}
	<HoverCard.Root openDelay={400} closeDelay={100}>
		<HoverCard.Trigger>
			{#snippet child({ props })}
				<div {...props} class="mb-1.5 flex items-center gap-2.5 rounded-md bg-muted/50 px-3 py-2">
					<button type="button" class="size-8 shrink-0 cursor-pointer" aria-label={senderName(n) || notificationLabel(n.type)} onclick={() => openSender(n)}>{@render avatar(n, 'size-8')}</button>
					<div class="min-w-0 flex-1">
						<div class="flex w-full min-w-0 items-center gap-2 text-sm font-medium">
							<button type="button" class="cursor-pointer truncate" onclick={() => openSender(n)}>{senderName(n)}</button>
							<Badge variant="secondary" class="shrink-0 text-3xs text-muted-foreground">{notificationLabel(n.type)}</Badge>
							{#if !expired && !n.seen}<span class="ml-auto size-2 shrink-0 rounded-full bg-blue-500"></span>{/if}
						</div>
						{#if n.type === 'invite' && d.worldId}
							<div class="text-xs"><Location location={d.worldId} hint={d.worldName ?? ''} grouphint={d.groupName ?? ''} /></div>
						{:else if (n.type === 'group.queueReady' || n.type === 'instance.closed') && d.location}
							<div class="text-xs"><Location location={d.location} hint={d.worldName ?? ''} grouphint={d.groupName ?? ''} /></div>
						{/if}
						{#if message(n)}<div class="truncate text-xs text-muted-foreground select-none">{message(n)}</div>{/if}
					</div>
					<div class="flex h-full shrink-0 flex-col items-end justify-between gap-1">
						{#if created}<span class="text-3xs whitespace-nowrap text-muted-foreground" title={formatDateFilter(created, 'long')}>{fromNow(created, center.now)}</span>{/if}
						<div class="flex items-center gap-1">
							{#if !expired}
								{#if n.type === 'friendRequest'}{@render action(m.view_notification_actions_accept(), () => accept(n), Check)}{/if}
								{#if n.type === 'invite'}{@render action(m.view_notification_actions_decline_with_message(), () => (inviteTarget = n), MessageCircle)}{/if}
								{#if n.type === 'requestInvite'}
									{#if canSendInvite}{@render action(m.view_notification_actions_invite(), () => sendInvite(n), Check)}{/if}
									{@render action(m.view_notification_actions_decline_with_message(), () => (requestTarget = n), MessageCircle)}
								{/if}
								{#each n.responses ?? [] as response (`${response.text}:${response.type}`)}
									{@render action(response.text, () => respond(n, response), responseIcon(n, response))}
								{/each}
								{#if canDecline(n)}{@render action(m.view_notification_actions_decline(), () => (shiftKey.held ? act(n, hideNotification) : decline(n)), X, true)}{/if}
							{/if}
							{#if canOpenModeration(n)}{@render action(m.view_notification_actions_open_moderation(), () => openModeration(n), ShieldUser)}{/if}
							{#if n.type !== 'friendRequest' && n.type !== 'ignoredFriendRequest'}{@render action(m.view_notification_actions_delete_log(), () => removeLog(n), Trash2, true)}{/if}
						</div>
					</div>
				</div>
			{/snippet}
		</HoverCard.Trigger>
		<HoverCard.Content side="left" sideOffset={8} class="w-100 p-3">
			<div class="mb-2 flex items-center gap-2">
				{@render avatar(n, 'size-8 shrink-0', isGroupNotice(n) ? 'rounded' : 'rounded-full')}
				<div class="min-w-0">
					<p class="truncate text-sm font-medium">{senderName(n) || n.type}</p>
					<p class="text-xs text-muted-foreground">{notificationLabel(n.type)}</p>
				</div>
			</div>
			{#if isGroupNotice(n)}
				{#if n.title}<p class="mb-1 text-sm font-medium">{n.title}</p>{/if}
				{#if n.message}<p class="text-xs leading-relaxed wrap-break-word whitespace-pre-line text-muted-foreground">{n.message}</p>{/if}
			{:else if FRIEND_NOTIFICATION_TYPES.has(n.type)}
				{#if d.worldId}<div class="mb-1 text-xs"><Location location={d.worldId} hint={d.worldName ?? ''} /></div>{/if}
				{#if message(n)}<p class="text-xs leading-relaxed wrap-break-word text-muted-foreground">{n.message || d.inviteMessage || d.requestMessage || d.responseMessage}</p>{/if}
			{:else}
				{#if n.title}<p class="mb-1 text-sm font-medium">{n.title}</p>{/if}
				{#if message(n)}<p class="text-xs leading-relaxed wrap-break-word whitespace-pre-line text-muted-foreground">{message(n)}</p>{/if}
			{/if}
			{#if created}
				<Separator class="my-2" />
				<div class="flex items-center gap-2 text-3xs text-muted-foreground"><CalendarDays class="size-3" />{formatDateFilter(created, 'long')}</div>
			{/if}
		</HoverCard.Content>
	</HoverCard.Root>
{/snippet}

<Sheet.Root bind:open={center.open}>
	<Sheet.Content side="right" class="flex flex-col px-1 p-0 sm:max-w-md" onOpenAutoFocus={(e) => e.preventDefault()}>
		<Sheet.Header class="border-b px-4 pt-4 pb-3">
			<div class="flex items-center pr-6"><Sheet.Title>{m.side_panel_notification_center_title()}</Sheet.Title></div>
		</Sheet.Header>
		<Tooltip.Provider>
			<Tabs.Root bind:value={() => tab, (v) => { if (v !== tab) void center.flushSeen(); tab = v as Category; }} class="flex min-h-0 flex-1 flex-col">
				<Tabs.List class="mt-2 mr-4 ml-2 grid w-auto grid-cols-3">
					{#each [['friend', m.side_panel_notification_center_tab_friend()], ['group', m.side_panel_notification_center_tab_group()], ['other', m.side_panel_notification_center_tab_other()]] as [value, label] (value)}
						<Tabs.Trigger {value}>
							{label}
							{#if lists[value as Category].unseen.length}<span class="ml-1 text-xs text-muted-foreground">({lists[value as Category].unseen.length})</span>{/if}
						</Tabs.Trigger>
					{/each}
				</Tabs.List>
				{#each ['friend', 'group', 'other'] as value (value)}
					{@const list = lists[value as Category]}
					<Tabs.Content {value} class="mt-0 min-h-0 flex-1 overflow-hidden">
						<div class="flex h-full flex-col overflow-hidden">
							<div class="flex-1 overflow-y-auto">
								{#if list.unseen.length || list.recent.length}
									<div class="w-full px-2 py-2">
										{#each list.unseen as n (n.id)}{@render item(n)}{/each}
										{#if list.recent.length}
											<div class="flex items-center gap-2 px-2.5 py-2">
												<Separator class="flex-1" />
												<span class="shrink-0 text-3xs tracking-wider text-muted-foreground uppercase">{m.side_panel_notification_center_past_notifications()}</span>
												<Separator class="flex-1" />
											</div>
											{#each list.recent as n (n.id)}{@render item(n)}{/each}
										{/if}
									</div>
								{:else}
									<div class="flex items-center justify-center p-8 text-sm text-muted-foreground">{m.side_panel_notification_center_no_new_notifications()}</div>
								{/if}
								{#if error}<p class="px-4 text-xs text-destructive">{error}</p>{/if}
								<div class="flex justify-center py-3"><Button variant="secondary" size="sm" class="text-xs" onclick={viewMore}>{m.side_panel_notification_center_view_more()}</Button></div>
							</div>
						</div>
					</Tabs.Content>
				{/each}
			</Tabs.Root>
		</Tooltip.Provider>
	</Sheet.Content>
</Sheet.Root>

<ActionDialogs bind:confirming />
<InviteResponseDialog bind:target={inviteTarget} type="response" onsent={() => {}} />
<InviteResponseDialog bind:target={requestTarget} type="requestResponse" onsent={() => {}} />
{#if boopFor}
	{@const target = boopFor}
	<BoopDialog bind:open={boopOpen} name={target.senderDisplayName ?? ''} onsend={(emoji) => act(target, () => boopBack(target, emoji))} />
{/if}
