<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { clock } from '#lib/helpers/clock.svelte.js';
	import Emoji from '#lib/components/common/emoji.svelte';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { untrack } from 'svelte';
	import Check from '@lucide/svelte/icons/check';
	import ImageIcon from '@lucide/svelte/icons/image';
	import MessageCircle from '@lucide/svelte/icons/message-circle';
	import ShieldUser from '@lucide/svelte/icons/shield-user';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import X from '@lucide/svelte/icons/x';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { sendBoop } from '#lib/people/invites-api.js';
	import { goto } from '$app/navigation';
	import BoopDialog from '#lib/components/invite/boop-dialog.svelte';
	import DataTable, { type Column } from '#lib/components/common/data-table.svelte';
	import DateCell from '#lib/components/common/date-cell.svelte';
	import InviteResponseDialog from '#lib/components/invite/invite-response-dialog.svelte';
	import Location from '#lib/components/instance/location.svelte';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { ApiError } from '#lib/api/client.js';
	import { groupHref, imageSrc, userHref } from '#lib/api/links.js';
	import type { Notification } from '#lib/api/types.js';
	import { imageViewer } from '#lib/content/image-viewer.svelte.js';
	import { canInvite } from '#lib/instances/instance-launch.svelte.js';
	import { desktop } from '#lib/agent/desktop.svelte.js';
	import { navNotify } from '#lib/nav/nav-notify.svelte.js';
	import { notificationFilterSetting } from '#lib/settings/page-settings.svelte.js';
	import { shiftKey } from '#lib/settings/table-settings.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { NOTIFICATION_FILTER_TYPES, NOTIFICATION_LABELS, boopView, canDecline, canOpenModeration, detailsOf, isNotificationExpired, linkHref, notificationGroupId, notificationLabel, openLink, respondAction, responseIcon, type NotificationResponse } from '#lib/notifications/notification-meta.js';
	import { showGroupMemberModeration } from '#lib/groups/group-moderation.svelte.js';
	import { notificationCenter } from '#lib/notifications/notification-center.svelte.js';
	import { canDeleteLog, filterNotificationLog, mergeNotificationLog, selectedLogRows } from '#lib/notifications/notification-log.js';
	import { acceptNotification, deleteNotification, deleteNotifications, hideNotification, inviteAndHide, loadNotificationLog, refreshNotifications, respondToNotification } from '#lib/notifications/notifications-api.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';

	// The original's Notifications table. Declining marks a row hidden, and deleting takes it off this
	// page. Neither removes the row from the database.
	//
	// The table is read over REST once when the page opens, and after that the notifications topic
	// (which the notification center already follows) keeps it current: its rows replace REST's for
	// the newest ones, so nothing is read again on an event. Rows older than the topic carries stay
	// as read.

	const FILTER_TYPES = NOTIFICATION_FILTER_TYPES.map((value) => ({ value, label: NOTIFICATION_LABELS[value] }));

	/** The table as last read over REST. */
	let restRows = $state.raw<Notification[]>([]);
	const rows = $derived(mergeNotificationLog(notificationCenter.allRows, restRows, appearance.maxTableSize.value));
	let loading = $state(false);
	let refreshing = $state(false);
	let loadError = $state('');
	const typeFilter = notificationFilterSetting();
	const types = $derived(typeFilter.value);
	let search = $state('');
	let confirming = $state<Confirming | undefined>();
	let inviteTarget = $state<Notification | undefined>();
	let requestTarget = $state<Notification | undefined>();
	let boop = $state<Notification | undefined>();
	const now = $derived(clock(60000).now);

	const account = $derived(vrchatAuth.ownerUserId);
	const currentLocation = $derived(sidebarData.currentLocation);
	const canSendInvite = $derived(!!currentLocation && desktop.gameRunning && canInvite(currentLocation, account, currentLocation));

	const shown = $derived(filterNotificationLog(rows, types, search));

	/** The ids picked for a bulk delete (upstream #1977). Only the ones the filters list count. */
	let selected = $state.raw<ReadonlySet<string>>(new Set());
	let deleting = $state.raw<{ current: number; total: number } | undefined>();
	const deletable = $derived(shown.filter(canDeleteLog));
	const picked = $derived(selectedLogRows(shown, selected));
	const allPicked = $derived(deletable.length > 0 && picked.length === deletable.length);

	function pick(row: Notification, value: boolean) {
		const next = new Set(selected);
		if (value) next.add(row.id);
		else next.delete(row.id);
		selected = next;
	}

	const isGroupId = (id: string | null | undefined) => !!id?.startsWith('grp_');
	const isExpired = (row: Notification) => isNotificationExpired(row, now);

	function groupLabel(row: Notification): string {
		const details = detailsOf(row);
		return row.senderDisplayName || details.groupName || row.linkText || '';
	}

	function setTypes(value: string[]) {
		typeFilter.value = value;
		navNotify.syncTray?.(false);
	}

	async function load() {
		const owner = account;
		if (!owner) return;
		loading = true;
		try {
			// Up to Table Max Entries (Settings > Interface), in the server's pages of at most 500.
			const result = await loadNotificationLog(owner, appearance.maxTableSize.value);
			if (owner !== account) return;
			restRows = result;
			loadError = '';
		} catch (err) {
			if (owner === account) loadError = ApiError.from(err).message;
		} finally {
			if (owner === account) loading = false;
		}
	}

	async function act(work: () => Promise<unknown>) {
		confirming = undefined;
		const owner = account;
		try {
			await work();
		} catch (err) {
			if (owner === account) {
				await load();
				if (owner === account) loadError = ApiError.from(err).message;
			}
			return;
		}
		if (owner === account) await load();
	}

	async function refresh() {
		refreshing = true;
		await act(refreshNotifications);
		refreshing = false;
	}

	const accept = (row: Notification) => (confirming = { get description() { return m.confirm_accept_friend_request(); }, run: () => act(() => acceptNotification(row)) });
	const acceptRequestInvite = (row: Notification) => (confirming = { get description() { return m.confirm_send_invite(); }, run: () => act(() => inviteAndHide(row, currentLocation)) });
	const hide = (row: Notification) => act(() => hideNotification(row));
	const removeLog = (row: Notification) => {
		// Gone from the table at once; from the topic's rows it goes with the server's delta.
		restRows = restRows.filter((r) => r.id !== row.id);
		return act(() => deleteNotification(row));
	};

	function removePicked() {
		// What is deleted is what the dialog counted, also when rows arrive while it is open.
		const targets = picked;
		if (!targets.length || deleting) return;
		confirming = {
			get description() { return m.view_notification_delete_selected_confirm({ count: targets.length }); },
			destructive: true,
			run: () => act(async () => {
				if (deleting) return;
				const owner = account;
				let current = 0;
				deleting = { current, total: targets.length };
				try {
					await deleteNotifications(targets, (row) => {
						deleting = { current: ++current, total: targets.length };
						restRows = restRows.filter((r) => r.id !== row.id);
						pick(row, false);
					});
				} finally {
					if (owner === account) deleting = undefined;
				}
			})
		};
	}

	function respond(row: Notification, response: NotificationResponse) {
		const action = respondAction(row, response);
		if (action.kind === 'navigate') goto(action.href);
		else if (action.kind === 'external') openLink(action.link);
		else if (action.kind === 'boop') boop = row;
		else act(() => respondToNotification(row, response));
	}

	$effect(() => {
		const owner = account;
		confirming = undefined;
		inviteTarget = undefined;
		requestTarget = undefined;
		boop = undefined;
		restRows = [];
		selected = new Set();
		deleting = undefined;
		loadError = '';
		if (!owner) return;
		untrack(() => {
			load().then(() => {
				if (owner === account && !loadError) void notificationCenter.markAllSeen();
			});
		});
	});

	const columns: Column<Notification>[] = [
		{ id: 'spacer', size: 20, minSize: 0, maxSize: 20 },
		{ id: 'select', size: 32, enableResizing: false, header: selectHeader, cell: selectCell },
		{ id: 'created_at', get label() { return m.table_notification_date(); }, size: 120, sortable: true, value: (row) => row.createdAt, cell: dateCell },
		{ id: 'type', get label() { return m.table_notification_type(); }, size: 180, cell: typeCell },
		{ id: 'senderUsername', get label() { return m.table_notification_user(); }, size: 150, class: 'overflow-hidden', cell: userCell },
		{ id: 'groupName', get label() { return m.table_notification_group(); }, size: 150, class: 'overflow-hidden', cell: groupCell },
		{ id: 'photo', get label() { return m.table_notification_photo(); }, size: 80, cell: photoCell },
		{ id: 'message', get label() { return m.table_notification_message(); }, minSize: 100, stretch: true, class: 'min-w-0 overflow-hidden', cell: messageCell },
		{ id: 'action', get label() { return m.table_notification_action(); }, size: 120, minSize: 120, maxSize: 120, class: 'text-right', cell: actionCell },
		{ id: 'trailing', size: 5, enableResizing: false }
	];
</script>

{#snippet selectHeader()}
	<Checkbox checked={allPicked} disabled={!deletable.length || !!deleting} aria-label={m.view_notification_select_all()} onCheckedChange={(value) => (selected = new Set(value ? deletable.map((row) => row.id) : []))} />
{/snippet}

{#snippet selectCell(row: Notification)}
	{#if canDeleteLog(row)}
		<Checkbox checked={selected.has(row.id)} disabled={!!deleting} aria-label={m.view_notification_select_row()} onCheckedChange={(value) => pick(row, value)} />
	{/if}
{/snippet}

{#snippet dateCell(row: Notification)}
	<DateCell value={row.createdAt} />
{/snippet}

{#snippet tip(text: string)}
	<Tooltip.Root delayDuration={500}>
		<Tooltip.Trigger class="block w-full min-w-0 truncate text-left">{text}</Tooltip.Trigger>
		<Tooltip.Content>{text}</Tooltip.Content>
	</Tooltip.Root>
{/snippet}

{#snippet typeCell(row: Notification)}
	{@const label = notificationLabel(row.type)}
	{@const details = detailsOf(row)}
	<Badge variant="outline" class="text-muted-foreground">
		{#if row.type === 'group.queueReady' || row.type === 'instance.closed'}
			<!-- The original opens the world and shows the instance on hover for these two. -->
			<Tooltip.Root>
				<Tooltip.Trigger>
					{#snippet child({ props })}
						<button {...props} type="button" class="cursor-pointer" onclick={() => details.location && userDialog.openWorld(details.location)}>{label}</button>
					{/snippet}
				</Tooltip.Trigger>
				{#if details.location}
					<Tooltip.Content side="top"><Location location={details.location} hint={details.worldName ?? ''} grouphint={details.groupName ?? ''} /></Tooltip.Content>
				{/if}
			</Tooltip.Root>
		{:else if row.link && row.type !== 'invite'}
			<Tooltip.Root>
				<Tooltip.Trigger>
					{#snippet child({ props })}
						<svelte:element this={linkHref(row.link) ? 'a' : 'button'} {...props} class="cursor-pointer" href={linkHref(row.link)} onclick={() => openLink(row.link)} role={linkHref(row.link) ? undefined : 'button'}>{label}</svelte:element>
					{/snippet}
				</Tooltip.Trigger>
				<Tooltip.Content side="top">{row.linkText}</Tooltip.Content>
			</Tooltip.Root>
		{:else}
			{label}
		{/if}
	</Badge>
{/snippet}

{#snippet userCell(row: Notification)}
	{#if row.senderUserId && !isGroupId(row.senderUserId)}
		<a class="block w-full min-w-0 cursor-pointer truncate" href={userHref(row.senderUserId)}>{row.senderDisplayName}</a>
	{:else if row.link?.startsWith('user:')}
		<a class="block w-full min-w-0 cursor-pointer truncate" href={linkHref(row.link)}>{row.linkText || row.senderDisplayName}</a>
	{:else if row.senderDisplayName && !isGroupId(row.senderUserId)}
		<span class="block w-full min-w-0 truncate">{row.senderDisplayName}</span>
	{/if}
{/snippet}

{#snippet groupCell(row: Notification)}
	{@const label = groupLabel(row)}
	{#if row.senderUserId && (row.type === 'groupChange' || isGroupId(row.senderUserId))}
		<a class="block w-full min-w-0 cursor-pointer truncate" href={groupHref(row.senderUserId)}>{label}</a>
	{:else if row.type === 'groupChange' && row.senderDisplayName}
		<span class="block w-full min-w-0 truncate">{row.senderDisplayName}</span>
	{:else if row.link?.startsWith('group:') || row.link?.startsWith('event:')}
		<a class="block w-full min-w-0 cursor-pointer truncate" href={linkHref(row.link)}>{detailsOf(row).groupName || label}</a>
	{:else if detailsOf(row).groupName}
		<span class="block w-full min-w-0 truncate">{detailsOf(row).groupName}</span>
	{/if}
{/snippet}

{#snippet photoCell(row: Notification)}
	{@const url = detailsOf(row).imageUrl || row.imageUrl || boopView(row)?.imageUrl}
	{#if url && row.type === 'boop' && !url.startsWith('default_')}
		<!-- A boop's emoji plays when animated, as the original's Emoji component. -->
		<button type="button" class="block size-7.5 cursor-pointer" aria-label={m.dialog_gallery_icons_emoji()} onclick={() => imageViewer.show(url)}><Emoji {url} /></button>
	{:else if url && row.type !== 'boop'}
		<button type="button" class="cursor-pointer" aria-label={m.table_notification_photo()} onclick={() => imageViewer.show(url)}>
			<Avatar.Root class="size-7.5 rounded">
				<Avatar.Image src={imageSrc(url)} class="object-cover" />
				<Avatar.Fallback class="rounded"><ImageIcon class="size-4 text-muted-foreground" /></Avatar.Fallback>
			</Avatar.Root>
		</button>
	{/if}
{/snippet}

{#snippet messageCell(row: Notification)}
	{@const details = detailsOf(row)}
	<div class="w-full min-w-0">
		{#if row.type === 'invite' && details.worldId}
			<div class="w-full min-w-0"><Location location={details.worldId} hint={details.worldName ?? ''} grouphint={details.groupName ?? ''} /></div>
		{/if}
		{#if boopView(row)}
			{@render tip(boopView(row)!.text)}
		{:else if row.message && row.title}
			{@render tip(`${row.title}, ${row.message}`)}
		{:else if !row.message && row.title}
			{@render tip(row.title)}
		{:else if row.message && row.message !== `This is a generated invite to ${details.worldName}`}
			{@render tip(row.message)}
		{/if}
		{#if !row.message && details.inviteMessage}{@render tip(details.inviteMessage)}{/if}
		{#if !row.message && details.requestMessage}{@render tip(details.requestMessage)}{/if}
		{#if !row.message && details.responseMessage}{@render tip(details.responseMessage)}{/if}
	</div>
{/snippet}

{#snippet iconButton(label: string, run: () => void, icon: typeof Check, danger = false)}
	{@const Icon = icon}
	<Tooltip.Root>
		<Tooltip.Trigger>
			{#snippet child({ props })}
				<button {...props} type="button" aria-label={label} class="ml-1 inline-flex h-6 cursor-pointer items-center justify-center text-muted-foreground hover:text-foreground" onclick={run}>
					<Icon class={['h-4 w-4', danger && 'text-red-600']} />
				</button>
			{/snippet}
		</Tooltip.Trigger>
		<Tooltip.Content side="top">{label}</Tooltip.Content>
	</Tooltip.Root>
{/snippet}

{#snippet actionCell(row: Notification)}
	{@const showDecline = canDecline(row)}
	<div class="flex items-center justify-end gap-2">
		{#if row.senderUserId !== account && !isExpired(row)}
			<span class="inline-flex items-center gap-2">
				{#if row.type === 'friendRequest'}{@render iconButton(m.view_notification_actions_accept(), () => accept(row), Check)}{/if}
				{#if row.type === 'invite'}{@render iconButton(m.view_notification_actions_decline_with_message(), () => (inviteTarget = row), MessageCircle)}{/if}
				{#if row.type === 'requestInvite'}
					<span class="inline-flex items-center">
						{#if canSendInvite}{@render iconButton(m.view_notification_actions_invite(), () => acceptRequestInvite(row), Check)}{/if}
						{@render iconButton(m.view_notification_actions_decline_with_message(), () => (requestTarget = row), MessageCircle)}
					</span>
				{/if}
				{#each row.responses ?? [] as response (`${response.text}:${response.type}`)}
					{@render iconButton(
						response.text,
						() => respond(row, response),
						responseIcon(row, response)
					)}
				{/each}
				{#if showDecline}
					{@render iconButton(m.view_notification_actions_decline(), () => (shiftKey.held ? hide(row) : (confirming = { get description() { return m.confirm_decline_type({ type: row.type }); }, run: () => hide(row) })), X, shiftKey.held)}
				{/if}
			</span>
		{/if}
		{#if canOpenModeration(row)}{@render iconButton(m.view_notification_actions_open_moderation(), () => showGroupMemberModeration(notificationGroupId(row), '', 'join'), ShieldUser)}{/if}
		{#if canDeleteLog(row)}
			{@render iconButton(m.view_notification_actions_delete_log(), () => (shiftKey.held ? removeLog(row) : (confirming = { get description() { return m.confirm_delete_type({ type: row.type }); }, run: () => removeLog(row) })), shiftKey.held ? X : Trash2, shiftKey.held)}
		{/if}
	</div>
{/snippet}

<svelte:head>
	<title>{m.side_panel_notifications()} · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	<div class="flex h-full min-h-0 w-full flex-col">
		{#if !account}
			<LoginRequired>{m.view_notification_login()}</LoginRequired>
		{:else}
			<DataTable rows={shown} {columns} {loading} rowKey={(row) => row.id} persistKey="notifications" filtered={rows.length > 0} initialSort={{ id: 'created_at', desc: true }}>
				{#snippet toolbar()}
					<div class="mb-2 flex items-center justify-between gap-2">
						<MultiSelect class="max-w-1/2 min-w-50" values={types} options={FILTER_TYPES} placeholder={m.view_my_avatars_filter()} onchange={setTypes} />
						<div class="flex flex-row justify-end">
							<Input class="mx-2 my-0 h-8 min-w-50 flex-[0.4]" placeholder={m.view_favorite_worlds_search()} bind:value={search} />
							<RefreshButton class="flex-none" label={m.dialog_note_export_refresh()} hint="tooltip" loading={refreshing} onclick={refresh} />
						</div>
					</div>
					{#if picked.length || deleting}
						<div class="mb-2 flex items-center gap-2 text-sm">
							<span aria-live="polite">{deleting ? m.view_notification_delete_selected_progress(deleting) : m.view_notification_selected_count({ count: picked.length })}</span>
							<Button size="sm" variant="destructive" disabled={!!deleting} onclick={removePicked}>{m.view_notification_delete_selected()}</Button>
							<Button size="sm" variant="outline" disabled={!!deleting} onclick={() => (selected = new Set())}>{m.dialog_group_member_moderation_clear_selection()}</Button>
						</div>
					{/if}
					{#if loadError}<p class="mb-2 text-sm text-destructive">{loadError}</p>{/if}
				{/snippet}
			</DataTable>
		{/if}
	</div>
</Tooltip.Provider>

<ActionDialogs bind:confirming />
<InviteResponseDialog bind:target={inviteTarget} type="response" onsent={load} />
<InviteResponseDialog bind:target={requestTarget} type="requestResponse" onsent={load} />
<BoopDialog
	bind:open={() => !!boop, (open) => { if (!open) boop = undefined; }}
	name={boop?.senderDisplayName ?? ''}
	onsend={(emojiId) => {
		const sender = boop?.senderUserId;
		boop = undefined;
		if (sender) act(() => sendBoop(sender, emojiId));
	}}
/>
