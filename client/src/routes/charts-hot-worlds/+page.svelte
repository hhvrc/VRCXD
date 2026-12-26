<script lang="ts">
	import { EMPTY_STATE } from '#lib/styles.js';
	import { m } from '#lib/paraglide/messages.js';
	import DataTableEmpty from '#lib/components/common/data-table-empty.svelte';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { untrack } from 'svelte';
	import Info from '@lucide/svelte/icons/info';
	import MapPin from '@lucide/svelte/icons/map-pin';
	import RefreshCcw from '@lucide/svelte/icons/refresh-ccw';
	import TrendingDown from '@lucide/svelte/icons/trending-down';
	import TrendingUp from '@lucide/svelte/icons/trending-up';
	import Users from '@lucide/svelte/icons/users';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import { Separator } from '#lib/components/ui/separator/index.js';
	import * as Sheet from '#lib/components/ui/sheet/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import { groupHref, worldHref } from '#lib/api/links.js';
	import { isDarkMode } from '#lib/activity/charts.js';
	import { HotWorldsView, type HotMode } from '#lib/activity/hot-worlds.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's Hot Worlds chart: the top 20 worlds friends moved into over 7/30/90 days, or the
	// groups most current friends are in or visited, ranked by unique friends, in two columns with a bar per row,
	// and a side sheet listing which friends. Its state is hot-worlds.svelte.ts.

	const view = new HotWorldsView();
	const dark = $derived.by(() => (typeof document === 'undefined' ? true : isDarkMode()));

	const maxFriends = $derived(view.items[0]?.uniqueFriends || 1);
	const risingCount = $derived(view.items.filter((w) => w.trend === 'rising').length);
	const coolingCount = $derived(view.items.filter((w) => w.trend === 'cooling').length);
	const totalVisits = $derived(view.items.reduce((sum, w) => sum + w.visitCount, 0));
	const itemHref = (id: string) => (view.mode === 'groups' ? groupHref(id) : worldHref(id));

	function barWidth(uniqueFriends: number): string {
		return `${Math.max(4, (uniqueFriends / maxFriends) * 100)}%`;
	}

	$effect(() => {
		if (!vrchatAuth.ownerUserId) return;
		untrack(() => view.load());
	});
</script>

<svelte:head>
	<title>Hot Worlds · VRCXD</title>
</svelte:head>

{#if !vrchatAuth.ownerUserId}
	<LoginRequired>{m.view_charts_hot_worlds_login()}</LoginRequired>
{:else}
	<div class="pt-4">
		<div class="mt-0 flex items-center justify-between">
			<div class="mb-4 flex items-center gap-2">
				<span class="shrink-0">{m.view_charts_hot_worlds_header()}</span>
				<HoverCard.Root>
					<HoverCard.Trigger>
						{#snippet child({ props })}
							<span {...props}><Info class="ml-1 size-3 opacity-70" /></span>
						{/snippet}
					</HoverCard.Trigger>
					<HoverCard.Content side="bottom" align="start" class="w-75">
						<div class="text-xs">
							{view.mode === 'groups' ? m.view_charts_hot_worlds_tips_groups() : m.view_charts_hot_worlds_tips_description()}
						</div>
					</HoverCard.Content>
				</HoverCard.Root>
			</div>

			<div class="flex items-center gap-2">
				<ToggleGroup.Root variant="outline" type="single" value={view.mode} onValueChange={(value) => value && view.setMode(value as HotMode)}>
					<ToggleGroup.Item value="worlds">{m.dialog_user_worlds_header()}</ToggleGroup.Item>
					<ToggleGroup.Item value="groups">{m.dialog_user_groups_header()}</ToggleGroup.Item>
				</ToggleGroup.Root>
				<ToggleGroup.Root variant="outline" type="single" value={String(view.days)} onValueChange={(value) => value && view.setDays(parseInt(value, 10))}>
					<ToggleGroup.Item value="7">{m.view_charts_hot_worlds_period_days_7()}</ToggleGroup.Item>
					<ToggleGroup.Item value="30">{m.view_charts_hot_worlds_period_days_30()}</ToggleGroup.Item>
					<ToggleGroup.Item value="90">{m.view_charts_hot_worlds_period_days_90()}</ToggleGroup.Item>
				</ToggleGroup.Root>
			</div>
		</div>

		{#if view.loading}
			<div class="mt-[100px] flex items-center justify-center">
				<RefreshCcw class="size-6 animate-spin text-muted-foreground" />
			</div>
		{:else if view.error}
			<p class="mt-[100px] text-center text-sm text-destructive">{m.view_charts_hot_worlds_load_failed({ error: view.error })}</p>
		{:else if view.items.length === 0}
			<div class="mt-[100px] flex flex-col items-center justify-center">
				<DataTableEmpty />
				{#if view.mode === 'groups'}<p class="max-w-md text-center text-xs text-muted-foreground">{m.view_charts_hot_worlds_tips_groups()}</p>{/if}
			</div>
		{:else}
			<div class="mx-auto mt-3 flex max-w-[1100px] items-center gap-3">
				<div class="flex items-center gap-2 rounded-lg border px-3 py-2">
					<MapPin class="size-3.5 text-muted-foreground" />
					<span class="text-sm font-medium">{totalVisits.toLocaleString()}</span>
					<span class="text-xs text-muted-foreground">{m.view_charts_hot_worlds_stats_total_visits()}</span>
				</div>
				{#if risingCount > 0}
					<div class="flex items-center gap-2 rounded-lg border px-3 py-2">
						<TrendingUp class="size-3.5 text-green-500/50" />
						<span class="text-sm font-medium">{risingCount}</span>
						<span class="text-xs text-muted-foreground">{m.view_charts_hot_worlds_stats_rising()}</span>
					</div>
				{/if}
				{#if coolingCount > 0}
					<div class="flex items-center gap-2 rounded-lg border px-3 py-2">
						<TrendingDown class="size-3.5 text-blue-400/50" />
						<span class="text-sm font-medium">{coolingCount}</span>
						<span class="text-xs text-muted-foreground">{m.view_charts_hot_worlds_stats_cooling()}</span>
					</div>
				{/if}
				<span class="ml-auto text-xs text-muted-foreground/50">{m.view_charts_hot_worlds_sorted_by()}</span>
			</div>

			<div class="mx-auto mt-3 flex max-w-[1100px] gap-x-6">
				{#each view.columns as column, colIdx (colIdx)}
					<div class="min-w-0 flex-1">
						{#each column as world (world.id)}
							<button
								type="button"
								class="group flex w-full cursor-pointer items-start gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent {world.rank === 1 ? 'bg-primary/[0.04]' : ''}"
								onclick={() => view.open(world)}
							>
								<span class="mt-0.5 w-6 shrink-0 text-right font-mono text-sm font-bold {world.rank === 1 ? 'text-primary' : 'text-muted-foreground'}">#{world.rank}</span>
								<div class="min-w-0 flex-1">
									<div class="flex items-center gap-1.5">
										<span class="block max-w-[380px] cursor-pointer truncate text-sm font-medium hover:underline">{world.name}</span>
										{#if world.trend === 'rising'}
											<TrendingUp class="size-3 shrink-0 text-green-500/50" />
										{:else if world.trend === 'cooling'}
											<TrendingDown class="size-3 shrink-0 text-blue-400/50" />
										{/if}
									</div>
									<div class="mt-0.5 text-xs text-muted-foreground">
										{m.view_charts_hot_worlds_stats_line_friends({ count: world.uniqueFriends })}
										<span class="text-muted-foreground/50">({#if world.memberCount !== undefined}{m.view_charts_hot_worlds_stats_line_members({ count: world.memberCount })}, {/if}{m.view_charts_hot_worlds_stats_line_visits({ count: world.visitCount })})</span>
									</div>
									<div class="mt-1.5 h-2 w-full overflow-hidden rounded-full {dark ? 'bg-white/[0.08]' : 'bg-black/[0.06]'}">
										<div class="h-full rounded-full transition-all duration-500 {dark ? 'bg-white/[0.45]' : 'bg-black/[0.25]'}" style="width: {barWidth(world.uniqueFriends)}"></div>
									</div>
								</div>
							</button>
						{/each}
					</div>
				{/each}
			</div>
		{/if}
	</div>

	<Sheet.Root open={!!view.selected} onOpenChange={(open) => { if (!open) view.close(); }}>
		<Sheet.Content side="right" class="w-[340px] sm:max-w-[340px]">
			<Sheet.Header class="px-5">
				<Sheet.Title class="text-left">
					<a class="text-left text-base font-semibold hover:underline" href={view.selected ? itemHref(view.selected.id) : undefined}>{view.selected?.name}</a>
				</Sheet.Title>
			</Sheet.Header>

			{#if view.selected}
				<div class="flex flex-col gap-4 overflow-y-auto px-5">
					<div class="flex flex-wrap items-center gap-2">
						<span class="inline-flex items-center gap-1 rounded-full bg-primary/10 px-2.5 py-1 text-xs font-medium">
							<Users class="size-3" />
							{m.view_charts_hot_worlds_stats_line_friends({ count: view.selected.uniqueFriends })}
						</span>
						{#if view.selected.memberCount !== undefined}
							<span class="inline-flex items-center gap-1 rounded-full bg-muted px-2.5 py-1 text-xs text-muted-foreground">
								{m.view_charts_hot_worlds_stats_line_members({ count: view.selected.memberCount })}
							</span>
						{/if}
						<span class="inline-flex items-center gap-1 rounded-full bg-muted px-2.5 py-1 text-xs text-muted-foreground">
							<MapPin class="size-3" />
							{m.view_charts_hot_worlds_stats_line_visits({ count: view.selected.visitCount })}
						</span>
						{#if view.selected.trend === 'rising'}
							<span class="inline-flex items-center gap-1 rounded-full bg-green-500/10 px-2.5 py-1 text-xs text-green-500/70">
								<TrendingUp class="size-3" />
								{m.view_charts_hot_worlds_trend_rising()}
							</span>
						{:else if view.selected.trend === 'cooling'}
							<span class="inline-flex items-center gap-1 rounded-full bg-blue-400/10 px-2.5 py-1 text-xs text-blue-400/70">
								<TrendingDown class="size-3" />
								{m.view_charts_hot_worlds_trend_cooling()}
							</span>
						{/if}
					</div>

					<Separator />

					<div>
						<div class="mb-2 text-xs font-medium tracking-wide text-muted-foreground/70 uppercase">{view.mode === 'groups' ? m.dialog_group_tags_friends() : m.view_charts_hot_worlds_sheet_friends_who_visited()}</div>
						{#if view.loadingFriends}
							<div class="flex items-center justify-center py-8">
								<RefreshCcw class="size-4 animate-spin text-muted-foreground" />
							</div>
						{:else if view.friends.length === 0}
							<div class="{EMPTY_STATE} text-xs">{view.mode === 'groups' ? m.common_no_data() : m.view_charts_hot_worlds_no_friend_data()}</div>
						{:else}
							<div class="space-y-0.5">
								{#each view.friends as friend (friend.userId)}
									<button
										type="button"
										class="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-2 text-left text-sm transition-colors hover:bg-accent"
										onclick={() => userDialog.open(friend.userId)}
									>
										<span class="min-w-0 flex-1 truncate">{friend.displayName}</span>
										{#if friend.isMember}
											<span class="shrink-0 rounded-md bg-primary/10 px-1.5 py-0.5 text-2xs">{m.view_charts_hot_worlds_known_member()}</span>
										{/if}
										{#if friend.visitCount > 0}
											<span class="shrink-0 rounded-md bg-muted px-1.5 py-0.5 text-2xs text-muted-foreground tabular-nums">{friend.visitCount}×</span>
										{/if}
									</button>
								{/each}
							</div>
						{/if}
					</div>
				</div>
			{/if}
		</Sheet.Content>
	</Sheet.Root>
{/if}
