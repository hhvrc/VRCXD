<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { onModerationChange } from '#lib/people/player-moderations.js';
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import ActionDialogs from '#lib/components/dialogs/action-dialogs.svelte';
	import DataTable, { type Column } from '#lib/components/common/data-table.svelte';
	import DateCell from '#lib/components/common/date-cell.svelte';
	import LogDeleteButton from '#lib/components/common/log-delete-button.svelte';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { onReconnect } from '#lib/api/live.svelte.js';
	import { userHref } from '#lib/api/links.js';
	import type { PlayerModeration } from '#lib/api/types.js';
	import { ModerationTable } from '#lib/activity/log-table.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's Moderation view over the account's player moderations, as the sync mirrors
	// them. Removing one goes to VRChat first, like the original.
	const TYPES = [
		{ value: 'block', get label() { return m.view_moderation_filters_block(); } },
		{ value: 'unblock', get label() { return m.view_moderation_filters_unblock(); } },
		{ value: 'mute', get label() { return m.view_moderation_filters_mute(); } },
		{ value: 'unmute', get label() { return m.view_moderation_filters_unmute(); } },
		{ value: 'interactOn', get label() { return m.view_moderation_filters_interactOn(); } },
		{ value: 'interactOff', get label() { return m.view_moderation_filters_interactOff(); } },
		{ value: 'muteChat', get label() { return m.view_moderation_filters_muteChat(); } },
		{ value: 'unmuteChat', get label() { return m.view_moderation_filters_unmuteChat(); } }
	];
	const table = new ModerationTable<PlayerModeration>(
		TYPES,
		'VRCX_playerModerationTableFilters',
		(row, term) => !term || row.sourceDisplayName.toLowerCase().includes(term) || row.targetDisplayName.toLowerCase().includes(term)
	);

	function remove(row: PlayerModeration) {
		return table.change(row.sourceUserId, `${encodeURIComponent(row.targetUserId)}/${row.type}`);
	}

	function clearType(type: string) {
		const owner = vrchatAuth.ownerUserId;
		table.confirming = {
			get title() { return m.view_moderation_clear_confirm_title(); },
			description: m.view_moderation_clear_confirm_description({ type }),
			confirmText: m.view_moderation_clear_all(),
			destructive: true,
			run: () => table.change(owner, type)
		};
	}

	$effect(() => {
		vrchatAuth.ownerUserId;
		untrack(table.load);
	});
	$effect(() => onModerationChange(table.load));
	$effect(() => onReconnect(table.load));

	const columns: Column<PlayerModeration>[] = [
		{ id: 'spacer', size: 20, minSize: 0, maxSize: 20 },
		{ id: 'created', get label() { return m.table_moderation_date(); }, size: 120, sortable: true, value: (row) => row.createdAt, cell: dateCell },
		{ id: 'type', get label() { return m.table_moderation_type(); }, size: 140, cell: typeCell },
		{ id: 'sourceDisplayName', get label() { return m.table_moderation_source(); }, size: 120, class: 'overflow-hidden', cell: sourceCell },
		{ id: 'targetDisplayName', get label() { return m.table_moderation_target(); }, size: 200, minSize: 80, stretch: true, cell: targetCell },
		{ id: 'action', get label() { return m.table_moderation_action(); }, size: 80, minSize: 80, maxSize: 80, class: 'text-right', cell: actionCell },
		{ id: 'trailing', size: 5, enableResizing: false }
	];
</script>

{#snippet dateCell(row: PlayerModeration)}
	<DateCell value={row.createdAt} />
{/snippet}

{#snippet typeCell(row: PlayerModeration)}
	<Badge variant="outline" class="text-muted-foreground">{table.typeLabel(row.type)}</Badge>
{/snippet}

{#snippet sourceCell(row: PlayerModeration)}
	<a class="block w-full min-w-0 cursor-pointer truncate pr-2.5" href={userHref(row.sourceUserId)}>{row.sourceDisplayName}</a>
{/snippet}

{#snippet targetCell(row: PlayerModeration)}
	<a class="block w-full cursor-pointer wrap-break-word whitespace-normal pr-2.5" href={userHref(row.targetUserId)}>{row.targetDisplayName}</a>
{/snippet}

{#snippet actionCell(row: PlayerModeration)}
	{#if row.sourceUserId === vrchatAuth.ownerUserId}
		<div class="flex justify-end">
			<LogDeleteButton
				label="Delete moderation"
				remove={() => remove(row)}
				confirm={() => (table.confirming = { description: `Continue? Moderation ${row.type}`, run: () => remove(row) })}
			/>
		</div>
	{/if}
{/snippet}

<svelte:window onfocus={table.load} />

<svelte:head>
	<title>Moderation · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	<div class="flex h-full min-h-0 w-full flex-col">
		{#if !vrchatAuth.ownerUserId}
			<LoginRequired>{m.view_moderation_login()}</LoginRequired>
		{:else}
			<div class="mb-4 flex items-center">
				<MultiSelect class="w-full flex-1" values={table.types} options={TYPES} placeholder={m.view_moderation_filter_placeholder()} onchange={table.setTypes} />
				<Input class="mx-2.5 h-8 w-37.5 flex-[0.4]" placeholder={m.view_moderation_search_placeholder()} bind:value={table.search} />
				<DropdownMenu.Root>
					<DropdownMenu.Trigger disabled={table.loading}>
						{#snippet child({ props })}
							<Button {...props} class="mr-2.5 rounded-full" variant="ghost" size="icon-sm" aria-label={m.view_moderation_clear_type_placeholder()}><Trash2 class="size-4" /></Button>
						{/snippet}
					</DropdownMenu.Trigger>
					<DropdownMenu.Content align="end" class="w-55">
						<DropdownMenu.Label>{m.view_moderation_clear_type_placeholder()}</DropdownMenu.Label>
						<DropdownMenu.Separator />
						{#each TYPES as type (type.value)}
							<DropdownMenu.Item onSelect={() => clearType(type.value)}>{type.label}</DropdownMenu.Item>
						{/each}
					</DropdownMenu.Content>
				</DropdownMenu.Root>
				<RefreshButton label={m.view_moderation_refresh_tooltip()} hint="tooltip" loading={table.loading} onclick={() => table.change(vrchatAuth.ownerUserId)} />
			</div>
			{#if table.error}<p class="mb-2 text-sm text-destructive">{table.error}</p>{/if}
			<DataTable
				rows={table.shown}
				{columns}
				loading={table.loading}
				rowKey={(row) => row.id}
				persistKey="moderation"
				initialSort={{ id: 'created', desc: true }}
				filtered={table.rows.length > 0}
			/>
		{/if}
	</div>
</Tooltip.Provider>

<ActionDialogs bind:confirming={table.confirming} />
