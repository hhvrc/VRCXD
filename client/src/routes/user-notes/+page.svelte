<script lang="ts">
	import { untrack } from 'svelte';
	import UserIcon from '@lucide/svelte/icons/user';
	import { ApiError } from '#lib/api/client.js';
	import { onReconnect } from '#lib/api/live.svelte.js';
	import { imageSrc, userHref } from '#lib/api/links.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import ClearableInput from '#lib/components/common/clearable-input.svelte';
	import DataTable, { type Column } from '#lib/components/common/data-table.svelte';
	import DateCell from '#lib/components/common/date-cell.svelte';
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { m } from '#lib/paraglide/messages.js';
	import { clearCopiedNote, memoHasNote, copyNotesToMemos, filterNotedUsers, loadNotedUsers, selectedShown, type NotedUser } from '#lib/people/user-notes.js';

	// Everyone the account has a VRChat note on (upstream issue 1988), with copying notes into
	// memos in bulk (upstream issue 1225).

	const UNSEEN_DAYS = [0, 30, 90, 180, 365];

	let rows = $state<NotedUser[]>([]);
	let revision = 0;
	let loading = $state(false);
	let copying = $state(false);
	let error = $state('');
	let notice = $state('');
	let search = $state('');
	let excludeFriends = $state(false);
	let unseenDays = $state(0);
	let selected = $state<Set<string>>(new Set());
	let confirming = $state<Confirming | undefined>();

	const shown = $derived(filterNotedUsers(rows, { search, excludeFriends, unseenDays }));
	const chosen = $derived(selectedShown(shown, selected));

	const unseenLabel = (days: number) => (days ? m.view_user_notes_unseen_days({ days }) : m.view_user_notes_unseen_any());

	async function load() {
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		const request = ++revision;
		loading = true;
		try {
			const data = await loadNotedUsers(account);
			// Another account may have been picked while this one was read.
			if (request !== revision || account !== vrchatAuth.ownerUserId) return;
			rows = data;
			error = '';
		} catch (err) {
			if (request === revision) error = ApiError.from(err).message;
		} finally {
			if (request === revision) loading = false;
		}
	}

	function toggle(userId: string) {
		const next = new Set(selected);
		if (!next.delete(userId)) next.add(userId);
		selected = next;
	}

	function selectShown() {
		selected = chosen.length === shown.length ? new Set() : new Set(shown.map((row) => row.userId));
	}

	function confirmClear(row: NotedUser) {
		const account = vrchatAuth.ownerUserId;
		if (!account || !memoHasNote(row)) return;
		confirming = {
			title: m.view_user_notes_clear(),
			confirmText: m.view_user_notes_clear(),
			destructive: true,
			description: m.view_user_notes_clear_confirm({ name: row.displayName, note: row.note }),
			run: async () => {
				confirming = undefined;
				if (account !== vrchatAuth.ownerUserId || copying) return;
				copying = true;
				notice = '';
				try {
					const cleared = await clearCopiedNote(account, row);
					if (account !== vrchatAuth.ownerUserId) return;
					notice = cleared ? m.view_user_notes_cleared() : m.view_user_notes_clear_changed();
					await load();
				} catch (err) {
					if (account === vrchatAuth.ownerUserId) error = ApiError.from(err).message;
				} finally {
					copying = false;
				}
			}
		};
	}

	function confirmCopy() {
		const account = vrchatAuth.ownerUserId;
		const userIds = chosen;
		if (!userIds.length) return;
		confirming = {
			title: m.view_user_notes_copy(),
			description: m.view_user_notes_copy_confirm({ count: userIds.length }),
			run: async () => {
				confirming = undefined;
				copying = true;
				notice = '';
				try {
					const result = await copyNotesToMemos(account, userIds);
					if (account !== vrchatAuth.ownerUserId) return;
					notice = m.view_user_notes_copied({ copied: result.copied, unchanged: result.unchanged, tooLong: result.tooLong.length });
					selected = new Set();
					await load();
				} catch (err) {
					error = ApiError.from(err).message;
				} finally {
					copying = false;
				}
			}
		};
	}

	$effect(() => {
		vrchatAuth.ownerUserId;
		untrack(() => {
			revision++;
			confirming = undefined;
			error = '';
			rows = [];
			selected = new Set();
			notice = '';
			load();
		});
	});
	$effect(() => onReconnect(load));

	const columns: Column<NotedUser>[] = [
		{ id: 'select', size: 55, cell: selectCell },
		{ id: 'avatar', get label() { return m.table_playerList_avatar(); }, size: 70, cell: avatarCell },
		{ id: 'displayName', get label() { return m.table_playerList_displayName(); }, size: 180, sortable: true, value: (row) => row.displayName, cell: nameCell },
		{ id: 'note', get label() { return m.view_user_notes_note(); }, minSize: 200, stretch: true, sortable: true, value: (row) => row.note, cell: noteCell },
		{ id: 'memo', get label() { return m.view_user_notes_memo(); }, size: 220, sortable: true, value: (row) => row.memo, cell: memoCell },
		{ id: 'friend', get label() { return m.view_user_notes_friend(); }, size: 90, sortable: true, value: (row) => (row.isFriend ? 1 : 0), cell: friendCell },
		{ id: 'lastSeen', get label() { return m.table_friendList_lastSeen(); }, size: 170, sortable: true, value: (row) => row.lastSeen, cell: seenCell }
	];
</script>

{#snippet selectCell(row: NotedUser)}
	<div class="flex items-center justify-center">
		<Checkbox checked={selected.has(row.userId)} aria-label={m.view_user_notes_select({ name: row.displayName })} onCheckedChange={() => toggle(row.userId)} />
	</div>
{/snippet}

{#snippet avatarCell(row: NotedUser)}
	<Avatar.Root class="size-6 rounded-full">
		<Avatar.Image src={imageSrc(row.thumbnailImageUrl)} class="object-cover" loading="lazy" />
		<Avatar.Fallback><UserIcon class="size-3 text-muted-foreground" /></Avatar.Fallback>
	</Avatar.Root>
{/snippet}

{#snippet nameCell(row: NotedUser)}
	<a class="block w-full truncate" href={userHref(row.userId)}>{row.displayName}</a>
{/snippet}

{#snippet noteCell(row: NotedUser)}
	<span class="block wrap-break-word whitespace-pre-wrap">{row.note}</span>
{/snippet}

{#snippet memoCell(row: NotedUser)}
	<span class="line-clamp-3 wrap-break-word whitespace-pre-wrap">{row.memo ?? ''}</span>
	{#if memoHasNote(row)}
		<Button variant="outline" size="sm" disabled={copying || loading} onclick={() => confirmClear(row)}>{m.view_user_notes_clear()}</Button>
	{/if}
{/snippet}

{#snippet friendCell(row: NotedUser)}
	{#if row.isFriend}<span>✓</span>{/if}
{/snippet}

{#snippet seenCell(row: NotedUser)}
	{#if row.lastSeen}<DateCell value={row.lastSeen} />{/if}
{/snippet}

<svelte:head>
	<title>{m.nav_tooltip_user_notes()} · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	<div class="flex h-full min-h-0 w-full flex-col">
		{#if !vrchatAuth.ownerUserId}
			<LoginRequired>{m.view_user_notes_login()}</LoginRequired>
		{:else}
			<div class="mb-4 flex flex-wrap items-center gap-2.5">
				<ClearableInput class="h-8 min-w-37.5 flex-1" placeholder={m.view_moderation_search_placeholder()} bind:value={search} />
				<label class="flex items-center gap-2 text-sm"><Switch bind:checked={excludeFriends} />{m.view_user_notes_exclude_friends()}</label>
				<Select.Root type="single" value={String(unseenDays)} onValueChange={(value) => (unseenDays = Number(value))}>
					<Select.Trigger size="sm" aria-label={m.view_user_notes_unseen()}>{unseenLabel(unseenDays)}</Select.Trigger>
					<Select.Content>
						{#each UNSEEN_DAYS as days (days)}
							<Select.Item value={String(days)} label={unseenLabel(days)} />
						{/each}
					</Select.Content>
				</Select.Root>
				<Button size="sm" variant="outline" disabled={!shown.length} onclick={selectShown}>{m.view_user_notes_select_all()}</Button>
				<Button size="sm" disabled={!chosen.length || copying} onclick={confirmCopy}>{m.view_user_notes_copy()} ({chosen.length})</Button>
				<RefreshButton label={m.view_moderation_refresh_tooltip()} hint="tooltip" {loading} onclick={load} />
			</div>
			{#if error}<p class="mb-2 text-sm text-destructive">{error}</p>{/if}
			{#if notice}<p class="mb-2 text-sm text-muted-foreground" role="status">{notice}</p>{/if}
			<DataTable rows={shown} {columns} {loading} rowKey={(row) => row.userId} persistKey="userNotes" initialSort={{ id: 'displayName', desc: false }} filtered={rows.length > 0} />
		{/if}
	</div>
</Tooltip.Provider>

<ActionDialogs bind:confirming />
