<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { COUNT_BADGE } from '#lib/styles.js';
	import { CalendarDate, getLocalTimeZone, today } from '@internationalized/date';
	import type { DateRange } from 'bits-ui';
	import CalendarRange from '@lucide/svelte/icons/calendar-range';
	import ArrowDown from '@lucide/svelte/icons/arrow-down';
	import Info from '@lucide/svelte/icons/info';
	import UserSearch from '@lucide/svelte/icons/user-search';
	import X from '@lucide/svelte/icons/x';
	import DataTable, { type Column } from '#lib/components/common/data-table.svelte';
	import ClearableInput from '#lib/components/common/clearable-input.svelte';
	import Location from '#lib/components/instance/location.svelte';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import * as Popover from '#lib/components/ui/popover/index.js';
	import { RangeCalendar } from '#lib/components/ui/range-calendar/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { AUDIT_LOG_MAX_DAYS, auditLogActors, auditLogRangeText, auditLogTypeName, calendarDayOf, groupModeration as M, type AuditLog, type CalendarDay } from '#lib/groups/group-moderation.svelte.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';

	// The original's GroupModerationLogsTab: the type filter applies on refresh, the date range and
	// the user filter (set by a row's Group History) and the moderator filter reload at once, and the
	// search narrows the loaded entries by description. The moderator choices are the actors in the
	// loaded rows, as the original's, so they cost no request.
	let { onexport }: { onexport: () => void } = $props();

	const todayDate = today(getLocalTimeZone());
	const minDate = todayDate.subtract({ days: AUDIT_LOG_MAX_DAYS });
	let dateOpen = $state(false);
	let dateRange = $state<DateRange>({ start: undefined, end: undefined });
	let calendarMonth = $state(todayDate.subtract({ months: 1 }));

	const toCalendar = (day: CalendarDay | undefined) => (day ? new CalendarDate(day.year, day.month, day.day) : undefined);

	// The filters outlive this tab (a trip to a user and back, another group), so the calendar is
	// loaded from them each time it opens, and shows the month the range ends in on the right.
	function openChanged(open: boolean) {
		dateOpen = open;
		if (!open) return;
		const end = toCalendar(calendarDayOf(M.logsEndDate));
		dateRange = { start: toCalendar(calendarDayOf(M.logsStartDate)), end };
		calendarMonth = (end ?? todayDate).subtract({ months: 1 });
	}

	function applyDateRange() {
		dateOpen = false;
		M.setLogsDateRange(dateRange.start, dateRange.end);
	}

	function clearDateRange() {
		dateOpen = false;
		M.clearLogsDateRange();
	}

	const actors = $derived(auditLogActors(M.logs));
	const typeOptions = $derived(M.auditLogTypes.map((type) => ({ value: type, label: auditLogTypeName(type) })));
	const shown = $derived.by(() => {
		const q = M.logsSearch.trim().toLowerCase();
		return q ? M.logs.filter((r) => (r.description ?? '').toLowerCase().includes(q)) : M.logs;
	});

	function hasData(data: unknown): boolean {
		return !!data && typeof data === 'object' && Object.keys(data).length > 0;
	}

	const columns: Column<AuditLog>[] = [
		{ id: 'created_at', get label() { return m.dialog_group_member_moderation_created_at(); }, size: 170, sortable: true, value: (row) => row.created_at ?? '', cell: createdCell },
		{ id: 'eventType', get label() { return m.dialog_group_member_moderation_type(); }, size: 190, sortable: true, value: (row) => row.eventType ?? '', cell: typeCell },
		{ id: 'actorDisplayName', get label() { return m.dialog_group_member_moderation_display_name(); }, size: 160, sortable: true, value: (row) => row.actorDisplayName ?? '', cell: actorCell },
		{ id: 'description', get label() { return m.dialog_group_member_moderation_description(); }, stretch: true, cell: descriptionCell },
		{ id: 'data', get label() { return m.dialog_group_member_moderation_data(); }, cell: dataCell }
	];
</script>

{#snippet createdCell(row: AuditLog)}
	<span>{formatDateFilter(row.created_at, 'long')}</span>
{/snippet}

{#snippet typeCell(row: AuditLog)}
	<span>{row.eventType}</span>
{/snippet}

{#snippet actorCell(row: AuditLog)}
	<button type="button" class="cursor-pointer truncate text-left" onclick={() => row.actorId && userDialog.open(row.actorId)}>{row.actorDisplayName}</button>
{/snippet}

{#snippet descriptionCell(row: AuditLog)}
	<span>
		{#if row.targetId?.startsWith('wrld_')}<Location location={row.targetId} />{/if}
		<span>{row.description}</span>
	</span>
{/snippet}

{#snippet rowMenu(row: AuditLog)}
	<ContextMenu.Content>
		<ContextMenu.Item disabled={!row.actorId} onSelect={() => row.actorId && M.setLogsActor(row.actorId, row.actorDisplayName ?? row.actorId)}>
			<UserSearch class="size-4" />
			{m.dialog_group_member_moderation_show_moderator_actions()}
		</ContextMenu.Item>
	</ContextMenu.Content>
{/snippet}

{#snippet dataCell(row: AuditLog)}
	<span>{hasData(row.data) ? JSON.stringify(row.data) : ''}</span>
{/snippet}

<div class="flex h-full min-h-0 flex-col gap-2">
	<div class="flex items-center gap-2">
		<RefreshButton label={m.dialog_note_export_refresh()} variant="outline" loading={M.loading} onclick={() => M.getAllGroupLogs()} />
		<span class="shrink-0 text-sm tabular-nums">{M.logs.length}</span>
		<MultiSelect values={M.selectedAuditLogTypes} options={typeOptions} placeholder={m.dialog_group_member_moderation_filter_type()} class="h-8 w-64 shrink-0" onchange={(values) => (M.selectedAuditLogTypes = values)} />
		<Popover.Root open={dateOpen} onOpenChange={openChanged}>
			<Popover.Trigger disabled={M.loading}>
				{#snippet child({ props })}
					<Button {...props} variant="outline" size="sm" class="h-8 shrink-0 gap-1.5" disabled={M.loading}>
						<CalendarRange class="size-4" />
						{m.dialog_group_member_moderation_date_range()}
						{#if M.logsStartDate || M.logsEndDate}<Badge variant="secondary" class={COUNT_BADGE}>1</Badge>{/if}
					</Button>
				{/snippet}
			</Popover.Trigger>
			<Popover.Content class="w-auto" side="bottom" align="end">
				<RangeCalendar bind:value={dateRange} bind:placeholder={calendarMonth} locale={appearance.appLanguage.value} minValue={minDate} maxValue={todayDate} numberOfMonths={2} />
				<div class="mt-3 flex items-center gap-2">
					<Tooltip.Root>
						<Tooltip.Trigger><Info class="size-4 text-muted-foreground" /></Tooltip.Trigger>
						<Tooltip.Content side="top">{m.dialog_group_member_moderation_date_range_limit()}</Tooltip.Content>
					</Tooltip.Root>
					<span class="text-sm tabular-nums">{auditLogRangeText(dateRange.start, dateRange.end)}</span>
					<Button variant="outline" class="ml-auto" size="sm" onclick={clearDateRange}>{m.view_favorite_clear()}</Button>
					<Button size="sm" onclick={applyDateRange}>{m.dialog_alertdialog_confirm()}</Button>
				</div>
			</Popover.Content>
		</Popover.Root>
		{#if !M.logsActorIds.length}
			<DropdownMenu.Root>
				<DropdownMenu.Trigger disabled={M.loading || !actors.length}>
					{#snippet child({ props })}
						<Button {...props} size="sm" variant="outline" class="h-8 shrink-0" disabled={M.loading || !actors.length}>
							{m.dialog_group_member_moderation_moderator()}
							<ArrowDown />
						</Button>
					{/snippet}
				</DropdownMenu.Trigger>
				<DropdownMenu.Content>
					{#each actors as actor (actor.actorId)}
						<DropdownMenu.Item onSelect={() => M.setLogsActor(actor.actorId, actor.actorDisplayName)}>{actor.actorDisplayName}</DropdownMenu.Item>
					{/each}
				</DropdownMenu.Content>
			</DropdownMenu.Root>
		{/if}
		{#if M.logsTargetIds.length}
			<Badge variant="secondary" class="h-8 shrink-0 gap-1">
				{M.logsTargetDisplayName}
				<button type="button" class="cursor-pointer disabled:cursor-not-allowed" disabled={M.loading} aria-label={m.dialog_group_member_moderation_clear_user_filter()} onclick={() => M.clearLogsTargetUser()}>
					<X class="size-3" />
				</button>
			</Badge>
		{/if}
		{#if M.logsActorIds.length}
			<Badge variant="secondary" class="h-8 shrink-0 gap-1">
				{m.dialog_group_member_moderation_moderator_filter({ name: M.logsActorDisplayName })}
				<button type="button" class="cursor-pointer disabled:cursor-not-allowed" disabled={M.loading} aria-label={m.dialog_group_member_moderation_clear_moderator_filter()} onclick={() => M.clearLogsActor()}>
					<X class="size-3" />
				</button>
			</Badge>
		{/if}
		<ClearableInput bind:value={M.logsSearch} class="flex-1" placeholder={m.view_favorite_worlds_search()} />
		<Button size="sm" variant="outline" onclick={onexport}>{m.dialog_group_member_moderation_export_logs()}</Button>
	</div>
	<DataTable rows={shown} {columns} loading={M.loading} persistKey="group-moderation:logs" pageSize={15} rowKey={(row) => String(row.id ?? `${row.created_at ?? ''}:${row.eventType ?? ''}`)} {rowMenu} />
</div>
