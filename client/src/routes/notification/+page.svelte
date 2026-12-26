<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { clock } from '#lib/helpers/clock.svelte.js';
	import Emoji from '#lib/components/common/emoji.svelte';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import Ban from '@lucide/svelte/icons/ban';
	import Check from '@lucide/svelte/icons/check';
	import ImageIcon from '@lucide/svelte/icons/image';
	import MessageCircle from '@lucide/svelte/icons/message-circle';
	import ShieldUser from '@lucide/svelte/icons/shield-user';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import X from '@lucide/svelte/icons/x';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { openExternalLink } from '#lib/nav/external-link.svelte.js';
	import { goto } from '$app/navigation';
	import BoopDialog from '#lib/components/invite/boop-dialog.svelte';
	import DataTable, { type Column } from '#lib/components/common/data-table.svelte';
	import DateCell from '#lib/components/common/date-cell.svelte';
	import InviteMessageDialog from '#lib/components/invite/invite-message-dialog.svelte';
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
	import { NOTIFICATION_FILTER_TYPES, NOTIFICATION_LABELS, asksBeforeResponding, boopView, canDecline, canOpenModeration, detailsOf, isNotificationExpired, linkHref, notificationGroupId, notificationLabel, respondAction, respondQuestion, responseIcon, stillOffers, webLink, type NotificationResponse } from '#lib/notifications/notification-meta.js';
	import { showGroupMemberModeration } from '#lib/groups/group-moderation.svelte.js';
	import { notificationCenter } from '#lib/notifications/notification-center.svelte.js';
	import { canBulk, canDeleteLog, canSelectRow, canSend, countByType, countLabels, filterNotificationLog, groupChoices, isMessage, mergeNotificationLog, personOf, selectedLogRows, stillOpen, type BulkAction, type BulkRequest, type GroupChoice, type ReplyKind } from '#lib/notifications/notification-log.js';
	import { acceptNotification, boopBack, bulkSummary, deleteNotification, deleteNotifications, hideNotification, inviteAndHide, invitePlace, loadNotificationLog, once, refreshNotifications, respondToNotification, runBulk } from '#lib/notifications/notifications-api.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';

	// The original's Notifications table. Declining marks a row hidden, and deleting takes it off this
	// page. Neither removes the row from the database.
	//
	// The table is read over REST once when the page opens, and after that the notifications topic
	// (which the notification center already follows) keeps it current: its rows replace REST's for
	// the newest ones, so nothing is read again on an event. Rows older than the topic carries stay
	// as read.

	const FILTER_TYPES = NOTIFICATION_FILTER_TYPES.map((value) => ({ value, label: NOTIFICATION_LABELS[value] }));

	const REPLY_KINDS: ReplyKind[] = ['invite', 'requestInvite'];
	/** How many senders or groups a confirmation names before it only counts the rest. */
	const NAMED = 10;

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
	/** Who the Boop dialog is open for: one row of its own, or the picked ones as they were counted. */
	let booping = $state.raw<{ targets: Notification[]; bulk?: string } | undefined>();
	const now = $derived(clock(60000).now);

	const account = $derived(vrchatAuth.ownerUserId);
	const currentLocation = $derived(sidebarData.currentLocation);
	const canSendInvite = $derived(!!currentLocation && desktop.gameRunning && canInvite(currentLocation, account, currentLocation));

	const shown = $derived(filterNotificationLog(rows, types, search));

	/** The ids picked for a bulk action (upstream #1977). Only the ones the filters list count. */
	let selected = $state.raw<ReadonlySet<string>>(new Set());
	let deleting = $state.raw<{ current: number; total: number } | undefined>();
	/** The bulk run under way, which Stop, an account switch and leaving the page end. */
	let bulk = $state.raw<{ request: BulkRequest; current: number; total: number; controller: AbortController; stopping?: boolean } | undefined>();
	/** What the last run left undone. It stays until the next one, since a toast is gone before a long reason is read. */
	let bulkProblem = $state('');
	/** The rows a saved message is being picked for, as they were counted when the picker opened. */
	let replying = $state.raw<{ kind: ReplyKind; targets: Notification[]; excluded: number } | undefined>();
	/** Kept apart, so the picker does not change its title while it closes. */
	let replyKind = $state<ReplyKind>('invite');
	/** The boops VRChat refused in the last run. Their rows are closed by then, so they are sent again from here. */
	let refusedBoops = $state.raw<{ rows: Notification[]; emoji: string } | undefined>();
	/** Rows a bulk message was, or may have been, sent for. One whose hiding failed stays listed as open, and must not get a second message. */
	let replied = $state.raw<ReadonlySet<string>>(new Set());
	const busy = $derived(!!deleting || !!bulk);
	const selectable = $derived(shown.filter((row) => canSelectRow(row, account, now)));
	const picked = $derived(selectable.filter((row) => selected.has(row.id)));
	const pickedToDelete = $derived(selectedLogRows(shown, selected));
	const pickedToAccept = $derived(picked.filter((row) => canBulk('accept', row, account, now)));
	const pickedToDecline = $derived(picked.filter((row) => canBulk('decline', row, account, now)));
	const pickedReplies = $derived(REPLY_KINDS.map((kind) => ({ kind, rows: picked.filter((row) => canReply(kind, row)) })).filter((group) => group.rows.length));
	const pickedResponses = $derived(groupChoices(picked, account, now));
	const pickedToInvite = $derived(canSendInvite && currentLocation ? picked.filter((row) => canMessage({ invite: currentLocation }, row)) : []);
	const pickedToBoop = $derived(sidebarData.me?.isBoopingEnabled === false ? [] : picked.filter((row) => canMessage({ boop: '' }, row)));
	const allPicked = $derived(selectable.length > 0 && picked.length === selectable.length);

	function canMessage(request: BulkRequest, row: Notification) {
		return !replied.has(row.id) && canSend(request, row, account, now);
	}

	const canReply = (kind: ReplyKind, row: Notification) => canMessage({ reply: kind, slot: 0, photo: null }, row);

	function openLink(link: string | null | undefined) {
		const url = webLink(link);
		if (url) openExternalLink(url);
	}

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

	/** Runs an action on the row as it is now: it may have been answered elsewhere while a dialog was open. */
	const actOn = (row: Notification, work: (current: Notification) => Promise<unknown>) => {
		const current = rows.find((r) => r.id === row.id) ?? row;
		return act(() => once(row, () => work(current)));
	};

	async function refresh() {
		refreshing = true;
		await act(refreshNotifications);
		refreshing = false;
	}

	const accept = (row: Notification) => (confirming = { get description() { return m.confirm_accept_friend_request(); }, run: () => actOn(row, acceptNotification) });
	/** Whether you are still where a confirmation said the invites go. */
	const stillAt = (location: string) => canSendInvite && currentLocation === location;
	const acceptRequestInvite = (row: Notification) => {
		// Where you were asked about is where the invite goes, or nowhere.
		const asked = currentLocation;
		if (!asked) return;
		confirming = {
			get description() { return m.confirm_send_invite() + '\n\n' + invitePlace(asked); },
			run: () => actOn(row, (current) => inviteAndHide(current, asked, () => stillAt(asked)))
		};
	};
	const hide = (row: Notification) => actOn(row, hideNotification);
	const removeLog = (row: Notification) => {
		// Gone from the table at once; from the topic's rows it goes with the server's delta.
		restRows = restRows.filter((r) => r.id !== row.id);
		return actOn(row, deleteNotification);
	};

	/** A confirmation's line for the picked rows the action does not take, so its count is not read as all of them. */
	const excludedLine = (count: number) => (count > 0 ? '\n\n' + m.view_notification_bulk_excluded({ count }) : '');

	/** The request under way still finishes, so the button says it was heard until it does. */
	function stopBulk() {
		if (!bulk) return;
		bulk.controller.abort();
		bulk = { ...bulk, stopping: true };
	}

	function bulkPicked(action: BulkAction) {
		// What is answered is what the dialog counted, also when rows arrive while it is open.
		const targets = action === 'accept' ? pickedToAccept : pickedToDecline;
		const excluded = picked.length - targets.length;
		if (!targets.length || busy) return;
		confirming = {
			get description() {
				const question = action === 'accept' ? m.view_notification_bulk_accept_confirm : m.view_notification_bulk_decline_confirm;
				return question({ count: targets.length }) + '\n\n' + countByType(targets) + excludedLine(excluded);
			},
			destructive: action === 'decline',
			run: () => sendBulk(action, targets)
		};
	}

	/** Sends what a confirmation counted, with progress and Stop, and says how it went. */
	function sendBulk(request: BulkRequest, targets: Notification[]) {
		return act(async () => {
			if (busy) return;
			const owner = account;
			const invitingTo = typeof request === 'object' && 'invite' in request ? request.invite : undefined;
			const controller = new AbortController();
			const show = (current: number) => (bulk = { request, current, total: targets.length, controller });
			const handled = new Set<string>();
			bulkProblem = '';
			refusedBoops = undefined;
			show(0);
			try {
				const outcome = await runBulk(request, targets, {
					signal: controller.signal,
					proceed: () => !invitingTo || stillAt(invitingTo),
					// The topic's row is the newest, so one answered in VRChat or another tab is not sent.
					isOpen: (row) => stillOpen(request, row, rows.find((r) => r.id === row.id), owner),
					onprogress: (current) => { if (bulk?.controller === controller) show(current); },
					onhandled: (row) => {
						if (owner !== account) return;
						handled.add(row.id);
						pick(row, false);
						if (!isMessage(request)) return;
						// Nor may the person's other rows get them a second invite or boop in a later run.
						const person = personOf(request, row);
						const same = person ? targets.filter((r) => personOf(request, r) === person) : [];
						replied = new Set([...replied, row.id, ...same.map((r) => r.id)]);
					}
				});
				if (owner !== account) return;
				const moved = outcome.unsent && invitingTo && !stillAt(invitingTo);
				const summary = bulkSummary(outcome) + (moved ? ' ' + m.view_notification_invite_moved() : '');
				if (typeof request === 'object' && 'boop' in request) {
					// A retry's rows are all closed, so the ones it did not get to are kept here as well.
					const left = request.again ? targets.filter((row) => !handled.has(row.id)) : outcome.failed.map((f) => f.row);
					if (left.length) refusedBoops = { rows: left, emoji: request.boop };
				}
				const { unhidden } = outcome;
				if (outcome.failed.length || outcome.uncertain.length || unhidden.length || outcome.unsent) {
					bulkProblem = summary;
					// Only the hiding is tried again, never the message.
					const retry = { label: m.notification_retry_hide(), onClick: () => { if (owner === account) void sendBulk('decline', unhidden); } };
					toast.warning(summary, unhidden.length ? { action: retry } : undefined);
				} else toast.success(summary);
			} finally {
				if (bulk?.controller === controller) bulk = undefined;
			}
		});
	}

	function pickReply(kind: ReplyKind, targets: Notification[]) {
		if (busy) return;
		replyKind = kind;
		replying = { kind, targets, excluded: picked.length - targets.length };
	}

	/** The picker closes at once; the run's progress and Stop are in the toolbar. */
	async function sendReplies(slot: number, photo: Blob | null) {
		if (replying) void sendBulk({ reply: replying.kind, slot, photo }, replying.targets);
	}

	const senders = (targets: Notification[]) => countLabels(targets.map((row) => row.senderDisplayName || row.senderUserId || row.id), NAMED);

	function invitePicked() {
		// Who is invited, and where, is what the dialog said, also when rows arrive or you move while it is open.
		const targets = pickedToInvite;
		const location = currentLocation;
		const excluded = picked.length - targets.length;
		if (!targets.length || !location || busy) return;
		confirming = {
			get description() { return m.view_notification_bulk_invite_confirm({ count: targets.length, place: invitePlace(location) }) + '\n\n' + senders(targets) + excludedLine(excluded); },
			run: () => sendBulk({ invite: location }, targets)
		};
	}

	function boopPicked() {
		const targets = pickedToBoop;
		if (!targets.length || busy) return;
		booping = { targets, bulk: m.view_notification_bulk_boop_confirm({ count: targets.length }) + '\n\n' + senders(targets) + excludedLine(picked.length - targets.length) };
	}

	function sendBoops(emoji: string) {
		if (!booping) return;
		const { targets, bulk } = booping;
		if (bulk) void sendBulk({ boop: emoji }, targets);
		else void actOn(targets[0], (current) => boopBack(current, emoji));
	}

	function respondPicked(choice: GroupChoice) {
		// What is answered is what the dialog counted, also when rows arrive while it is open.
		const targets = choice.rows;
		const excluded = picked.length - targets.length;
		if (busy) return;
		confirming = {
			get description() {
				const question = m.view_notification_bulk_respond_confirm({ count: targets.length, type: notificationLabel(choice.type), response: choice.text });
				return question + '\n\n' + countLabels(targets.map((row) => groupLabel(row) || notificationGroupId(row) || row.title || notificationLabel(row.type)), NAMED) + excludedLine(excluded);
			},
			destructive: choice.destructive,
			run: () => sendBulk({ respond: choice.key }, targets)
		};
	}

	function progressText({ request, current, total }: { request: BulkRequest; current: number; total: number }) {
		if (request === 'accept') return m.view_notification_bulk_accept_progress({ current, total });
		if (request === 'decline') return m.view_notification_bulk_decline_progress({ current, total });
		return m.view_notification_bulk_send_progress({ current, total });
	}

	function removePicked() {
		// What is deleted is what the dialog counted, also when rows arrive while it is open.
		const targets = pickedToDelete;
		const excluded = picked.length - targets.length;
		if (!targets.length || busy) return;
		confirming = {
			get description() { return m.view_notification_delete_selected_confirm({ count: targets.length }) + excludedLine(excluded); },
			destructive: true,
			run: () => act(async () => {
				if (busy) return;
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
		else if (action.kind === 'boop') booping = { targets: [row] };
		else {
			const run = () => actOn(row, async (current) => {
				if (!stillOffers(current, response)) throw new Error(m.dialog_info_push_expired());
				await respondToNotification(current, response);
			});
			if (asksBeforeResponding(row, response)) confirming = { get description() { return respondQuestion(row, response); }, destructive: responseIcon(row, response) === Ban, run };
			else void run();
		}
	}

	$effect(() => {
		const owner = account;
		confirming = undefined;
		inviteTarget = undefined;
		requestTarget = undefined;
		booping = undefined;
		refusedBoops = undefined;
		restRows = [];
		selected = new Set();
		replying = undefined;
		replied = new Set();
		deleting = undefined;
		bulk = undefined;
		bulkProblem = '';
		loadError = '';
		if (!owner) return;
		untrack(() => {
			load().then(() => {
				if (owner === account && !loadError) void notificationCenter.markAllSeen();
			});
		});
		return () => untrack(() => bulk?.controller.abort());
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
	<Checkbox checked={allPicked} disabled={!selectable.length || busy} aria-label={m.view_notification_select_all()} onCheckedChange={(value) => (selected = new Set(value ? selectable.map((row) => row.id) : []))} />
{/snippet}

{#snippet selectCell(row: Notification)}
	{#if canSelectRow(row, account, now)}
		<Checkbox checked={selected.has(row.id)} disabled={busy} aria-label={m.view_notification_select_row()} onCheckedChange={(value) => pick(row, value)} />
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
				<button {...props} type="button" aria-label={label} disabled={busy} class="ml-1 inline-flex h-6 cursor-pointer items-center justify-center text-muted-foreground hover:text-foreground disabled:cursor-default disabled:opacity-50" onclick={run}>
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
					{#if picked.length || busy}
						<div class="mb-2 flex flex-wrap items-center gap-2 text-sm">
							<span aria-live="polite">
								{#if deleting}{m.view_notification_delete_selected_progress(deleting)}
								{:else if bulk}{progressText(bulk)}
								{:else}{m.view_notification_selected_count({ count: picked.length })}{/if}
							</span>
							{#if bulk}<Button size="sm" variant="outline" disabled={bulk.stopping} onclick={stopBulk}>{m.view_notification_bulk_stop()}</Button>{/if}
							{#if pickedToAccept.length}<Button size="sm" disabled={busy} onclick={() => bulkPicked('accept')}>{m.view_notification_bulk_accept({ count: pickedToAccept.length })}</Button>{/if}
							{#if pickedToDecline.length}<Button size="sm" variant="destructive" disabled={busy} onclick={() => bulkPicked('decline')}>{m.view_notification_bulk_decline({ count: pickedToDecline.length })}</Button>{/if}
							{#each pickedReplies as { kind, rows: targets } (kind)}
								<Button size="sm" variant="secondary" disabled={busy} onclick={() => pickReply(kind, targets)}>{kind === 'invite' ? m.view_notification_bulk_reply_invite({ count: targets.length }) : m.view_notification_bulk_reply_request({ count: targets.length })}</Button>
							{/each}
							{#if pickedToInvite.length}<Button size="sm" variant="secondary" disabled={busy} onclick={invitePicked}>{m.view_notification_bulk_invite({ count: pickedToInvite.length })}</Button>{/if}
							{#if pickedToBoop.length}<Button size="sm" variant="secondary" disabled={busy} onclick={boopPicked}>{m.view_notification_bulk_boop({ count: pickedToBoop.length })}</Button>{/if}
							{#each pickedResponses as choice (choice.key)}
								<Button size="sm" variant={choice.destructive ? 'destructive' : 'secondary'} disabled={busy} onclick={() => respondPicked(choice)}>{m.view_notification_bulk_respond({ type: notificationLabel(choice.type), response: choice.text, count: choice.rows.length })}</Button>
							{/each}
							{#if pickedToDelete.length}<Button size="sm" variant="destructive" disabled={busy} onclick={removePicked}>{m.view_notification_delete_selected()}</Button>{/if}
							<Button size="sm" variant="outline" disabled={busy} onclick={() => (selected = new Set())}>{m.dialog_group_member_moderation_clear_selection()}</Button>
						</div>
					{/if}
					{#if bulkProblem}<p class="mb-2 text-sm break-words text-destructive" role="alert">{bulkProblem}</p>{/if}
					{#if refusedBoops}
						{@const { rows: refused, emoji } = refusedBoops}
						<Button class="mb-2" size="sm" variant="outline" disabled={busy} onclick={() => sendBulk({ boop: emoji, again: true }, refused)}>{m.view_notification_boop_retry()}</Button>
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
<InviteMessageDialog
	bind:open={() => !!replying, (open) => { if (!open) replying = undefined; }}
	type={replyKind === 'invite' ? 'response' : 'requestResponse'}
	bulk={replying ? m.view_notification_bulk_reply_confirm({ count: replying.targets.length }) + '\n\n' + senders(replying.targets) + excludedLine(replying.excluded) : ''}
	send={sendReplies}
/>
<BoopDialog
	bind:open={() => !!booping, (open) => { if (!open) booping = undefined; }}
	name={booping?.targets[0].senderDisplayName ?? ''}
	bulk={booping?.bulk}
	onsend={sendBoops}
/>
