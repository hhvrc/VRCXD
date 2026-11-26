<script lang="ts">
	import { EMPTY_STATE } from '#lib/styles.js';
	import { m } from '#lib/paraglide/messages.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { untrack } from 'svelte';
	import * as echarts from 'echarts';
	import Info from '@lucide/svelte/icons/info';
	import RefreshCcw from '@lucide/svelte/icons/refresh-ccw';
	import TrendingDown from '@lucide/svelte/icons/trending-down';
	import UserCheck from '@lucide/svelte/icons/user-check';
	import * as Card from '#lib/components/ui/card/index.js';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import { ApiError } from '#lib/api/client.js';
	import { worldHref } from '#lib/api/links.js';
	import { isDarkMode } from '#lib/activity/charts.js';
	import { fetchBestTime, fetchPeriodSummary } from '#lib/activity/social-api.js';
	import { averageText, dropPercent, hasPlaytime, heatGrid, isActivityPeriod, ranked, weekdayLabels, type ActivityPeriod, type BestTimeResult, type PeriodSummary } from '#lib/activity/social.js';
	import { timeToText } from '#lib/helpers/format.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// Not in the original: a page over the server's social aggregates (GET /1/accounts/{id}/social/...).
	// It is laid out like the Hot Worlds chart beside it (a period toggle, stat tiles, ranked rows
	// with a bar each) and draws the hour-of-week grid as the user dialog's Activity tab draws its
	// heatmaps. Hours and days are this browser's: its UTC offset goes with every request.

	let isLoading = $state(true);
	let loadError = $state('');
	let period = $state<ActivityPeriod>('30d');
	let summary = $state.raw<PeriodSummary | null>(null);
	let bestTime = $state.raw<BestTimeResult | null>(null);
	let gridEl: HTMLDivElement | undefined = $state();
	// A slower answer to an earlier period must not replace the one now chosen.
	let request = 0;

	const dark = $derived.by(() => (typeof document === 'undefined' ? true : isDarkMode()));
	const worlds = $derived(ranked(summary?.own.topWorlds ?? [], (w) => w.timeMs));
	const people = $derived(ranked(summary?.mostTimeWith.rows ?? [], (r) => r.timeMs));
	const regulars = $derived(ranked(summary?.nonFriendsOftenSeen.rows ?? [], (r) => r.sharedDays));
	const fading = $derived(ranked(summary?.fadingFriends.rows ?? [], (r) => r.dropMs));
	const grid = $derived(heatGrid(bestTime?.rows ?? [], appearance.weekStartsOn.value));
	const dayLabels = $derived(weekdayLabels(appearance.weekStartsOn.value));
	const HOUR_LABELS = Array.from({ length: 24 }, (_, index) => `${String(index).padStart(2, '0')}:00`);

	async function loadData() {
		if (!vrchatAuth.ownerUserId) return;
		const mine = ++request;
		isLoading = true;
		loadError = '';
		try {
			const [nextSummary, nextBestTime] = await Promise.all([fetchPeriodSummary(period), fetchBestTime(period)]);
			if (mine !== request) return;
			summary = nextSummary;
			bestTime = nextBestTime;
		} catch (err) {
			if (mine !== request) return;
			summary = null;
			bestTime = null;
			loadError = ApiError.from(err).message;
		} finally {
			if (mine === request) isLoading = false;
		}
	}

	function handlePeriodChange(value: string) {
		if (!isActivityPeriod(value)) return;
		period = value;
		loadData();
	}

	$effect(() => {
		if (!vrchatAuth.ownerUserId) return;
		untrack(() => loadData());
	});

	const GREEN_DARK = ['hsl(160, 40%, 24%)', 'hsl(150, 48%, 32%)', 'hsl(142, 55%, 38%)', 'hsl(142, 65%, 46%)', 'hsl(142, 80%, 55%)'];
	const GREEN_LIGHT = ['hsl(160, 40%, 82%)', 'hsl(155, 45%, 68%)', 'hsl(142, 55%, 55%)', 'hsl(142, 65%, 40%)', 'hsl(142, 76%, 30%)'];

	// The same heatmap as the user dialog's Activity tab (the original's buildHeatmapOption), with friends online for minutes online.
	function gridOption(isDark: boolean): echarts.EChartsOption {
		const scale = isDark ? GREEN_DARK : GREEN_LIGHT;
		return {
			tooltip: {
				confine: true,
				position: 'top',
				formatter: (params) => {
					const [hour, row] = (params as echarts.DefaultLabelFormatterCallbackParams).data as [number, number, number];
					const cell = grid.at(hour, row);
					return `${dayLabels[row]} ${HOUR_LABELS[hour]}<br/>${m.view_charts_activity_best_time_tooltip({ count: averageText(cell?.averageFriends ?? 0), most: cell?.mostFriends ?? 0 })}`;
				}
			},
			grid: { top: 6, left: 42, right: 16, bottom: 32 },
			xAxis: { type: 'category', data: HOUR_LABELS, splitArea: { show: false }, axisLine: { show: false }, axisLabel: { interval: 2, fontSize: 10 }, axisTick: { show: false } },
			yAxis: { type: 'category', data: dayLabels, inverse: true, splitArea: { show: false }, axisLabel: { fontSize: 11 }, axisTick: { show: false } },
			visualMap: {
				min: 0,
				max: 1,
				calculable: false,
				show: false,
				type: 'piecewise',
				dimension: 2,
				pieces: [
					{ min: 0, max: 0, color: isDark ? 'hsl(220, 15%, 12%)' : 'hsl(210, 30%, 95%)' },
					{ gt: 0, lte: 0.2, color: scale[0] },
					{ gt: 0.2, lte: 0.4, color: scale[1] },
					{ gt: 0.4, lte: 0.6, color: scale[2] },
					{ gt: 0.6, lte: 0.8, color: scale[3] },
					{ gt: 0.8, lte: 1, color: scale[4] }
				]
			},
			series: [
				{
					type: 'heatmap',
					data: grid.cells,
					emphasis: { itemStyle: { borderColor: isDark ? 'hsl(220, 15%, 18%)' : 'hsl(210, 18%, 78%)', borderWidth: 1.5, opacity: 0.92 } },
					itemStyle: { borderWidth: 1.5, borderColor: isDark ? 'hsl(220, 15%, 8%)' : 'hsl(0, 0%, 100%)', borderRadius: 2 }
				}
			],
			backgroundColor: 'transparent'
		};
	}

	// The chart lives with its element and is resized with it, as the Activity tab's are.
	$effect(() => {
		if (!gridEl || grid.peak <= 0) return;
		const chart = echarts.init(gridEl, dark ? 'dark' : undefined, { height: 240 });
		chart.setOption(gridOption(dark));
		const observer = new ResizeObserver((entries) => {
			for (const entry of entries) chart.resize({ width: entry.contentRect.width });
		});
		observer.observe(gridEl);
		return () => {
			observer.disconnect();
			chart.dispose();
		};
	});
</script>

<svelte:head>
	<title>{m.view_charts_activity_header()} · VRCXD</title>
</svelte:head>

{#snippet bar(percent: number)}
	<div class="mt-1.5 h-2 w-full overflow-hidden rounded-full {dark ? 'bg-white/[0.08]' : 'bg-black/[0.06]'}">
		<div class="h-full rounded-full transition-all duration-500 {dark ? 'bg-white/[0.45]' : 'bg-black/[0.25]'}" style="width: {percent}%"></div>
	</div>
{/snippet}

{#snippet rank(n: number)}
	<span class="mt-0.5 w-6 shrink-0 text-right font-mono text-sm font-bold {n === 1 ? 'text-primary' : 'text-muted-foreground'}">#{n}</span>
{/snippet}

{#snippet section(title: string, description: string)}
	<div class="mb-1 px-3">
		<div class="text-sm font-medium">{title}</div>
		<div class="text-xs text-muted-foreground/70">{description}</div>
	</div>
{/snippet}

{#snippet nothing()}
	<div class="{EMPTY_STATE} px-3 text-xs">{m.view_charts_activity_empty_list()}</div>
{/snippet}

{#snippet tile(value: string, label: string)}
	<div class="flex items-center gap-2 rounded-lg border px-3 py-2">
		<span class="text-sm font-medium">{value}</span>
		<span class="text-xs text-muted-foreground">{label}</span>
	</div>
{/snippet}

{#if !vrchatAuth.ownerUserId}
	<Card.Root>
		<Card.Header>
			<Card.Description>{m.view_charts_activity_login()}</Card.Description>
		</Card.Header>
	</Card.Root>
{:else}
	<div class="pt-4">
		<div class="mt-0 flex items-center justify-between">
			<div class="mb-4 flex items-center gap-2">
				<span class="shrink-0">{m.view_charts_activity_header()}</span>
				<HoverCard.Root>
					<HoverCard.Trigger>
						{#snippet child({ props })}
							<span {...props}><Info class="ml-1 size-3 opacity-70" /></span>
						{/snippet}
					</HoverCard.Trigger>
					<HoverCard.Content side="bottom" align="start" class="w-75">
						<div class="text-xs">{m.view_charts_activity_tips_description()}</div>
					</HoverCard.Content>
				</HoverCard.Root>
			</div>

			<div class="flex items-center gap-2">
				<ToggleGroup.Root variant="outline" type="single" value={period} onValueChange={handlePeriodChange}>
					<ToggleGroup.Item value="7d">{m.view_charts_hot_worlds_period_days_7()}</ToggleGroup.Item>
					<ToggleGroup.Item value="30d">{m.view_charts_hot_worlds_period_days_30()}</ToggleGroup.Item>
					<ToggleGroup.Item value="90d">{m.view_charts_hot_worlds_period_days_90()}</ToggleGroup.Item>
					<ToggleGroup.Item value="1y">{m.dialog_user_activity_period_365()}</ToggleGroup.Item>
					<ToggleGroup.Item value="all">{m.dialog_user_activity_period_all()}</ToggleGroup.Item>
				</ToggleGroup.Root>
			</div>
		</div>

		{#if isLoading && !summary}
			<div class="mt-[100px] flex items-center justify-center">
				<RefreshCcw class="size-6 animate-spin text-muted-foreground" />
			</div>
		{:else if loadError}
			<p class="mt-[100px] text-center text-sm text-destructive">{m.view_charts_activity_load_failed({ error: loadError })}</p>
		{:else if summary}
			{@const own = summary.own}
			<div class="mx-auto mt-3 flex max-w-[1100px] flex-wrap items-center gap-3 {isLoading ? 'opacity-60' : ''}">
				{@render tile(timeToText(own.totals.playtimeMs), m.view_charts_activity_stats_playtime())}
				{@render tile(own.totals.sessions.toLocaleString(), m.view_charts_activity_stats_sessions())}
				{@render tile(own.totals.activeDays.toLocaleString(), m.view_charts_activity_stats_active_days())}
				{@render tile(own.totals.worlds.toLocaleString(), m.view_charts_activity_stats_worlds())}
				{@render tile(own.streaks.longestStreak.toLocaleString(), m.view_charts_activity_stats_longest_streak())}
				{@render tile(own.streaks.currentStreak.toLocaleString(), m.view_charts_activity_stats_current_streak())}
				{@render tile(own.streaks.longestBreak.toLocaleString(), m.view_charts_activity_stats_longest_break())}
			</div>

			{#if !hasPlaytime(summary)}
				<p class="mx-auto mt-4 max-w-[1100px] px-3 text-xs text-muted-foreground">{m.view_charts_activity_no_game_log()}</p>
			{/if}

			<div class="mx-auto mt-5 grid max-w-[1100px] gap-x-6 gap-y-6 md:grid-cols-2 {isLoading ? 'opacity-60' : ''}">
				<div class="min-w-0">
					{@render section(m.view_charts_activity_most_time(), m.view_charts_activity_most_time_description())}
					{#each people as person (person.userId)}
						<button type="button" class="group flex w-full cursor-pointer items-start gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent" onclick={() => userDialog.open(person.userId)}>
							{@render rank(person.rank)}
							<div class="min-w-0 flex-1">
								<div class="flex items-center gap-1.5">
									<span class="block max-w-[380px] truncate text-sm font-medium group-hover:underline">{person.displayName}</span>
									{#if person.isFriend}
										<span title={m.view_charts_activity_friend()}><UserCheck class="size-3 shrink-0 text-green-500/60" aria-label={m.view_charts_activity_friend()} /></span>
									{/if}
								</div>
								<div class="mt-0.5 text-xs text-muted-foreground">
									{timeToText(person.timeMs)}
									<span class="text-muted-foreground/50">({m.view_charts_activity_days({ count: person.sharedDays })})</span>
								</div>
								{@render bar(person.percent)}
							</div>
						</button>
					{:else}
						{@render nothing()}
					{/each}
				</div>

				<div class="min-w-0">
					{@render section(m.view_charts_activity_top_worlds(), m.view_charts_activity_top_worlds_description())}
					{#each worlds as world (world.worldId)}
						<a class="group flex w-full items-start gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent" href={worldHref(world.worldId)}>
							{@render rank(world.rank)}
							<div class="min-w-0 flex-1">
								<span class="block max-w-[380px] truncate text-sm font-medium group-hover:underline">{world.worldName}</span>
								<div class="mt-0.5 text-xs text-muted-foreground">
									{timeToText(world.timeMs)}
									<span class="text-muted-foreground/50">({m.view_charts_activity_world_visits({ count: world.visits })})</span>
								</div>
								{@render bar(world.percent)}
							</div>
						</a>
					{:else}
						{@render nothing()}
					{/each}
				</div>

				<div class="min-w-0">
					{@render section(m.view_charts_activity_regulars(), m.view_charts_activity_regulars_description())}
					{#each regulars as person (person.userId)}
						<button type="button" class="group flex w-full cursor-pointer items-start gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent" onclick={() => userDialog.open(person.userId)}>
							{@render rank(person.rank)}
							<div class="min-w-0 flex-1">
								<span class="block max-w-[380px] truncate text-sm font-medium group-hover:underline">{person.displayName}</span>
								<div class="mt-0.5 text-xs text-muted-foreground">
									{m.view_charts_activity_days({ count: person.sharedDays })}
									<span class="text-muted-foreground/50">({timeToText(person.timeMs)})</span>
								</div>
								{@render bar(person.percent)}
							</div>
						</button>
					{:else}
						{@render nothing()}
					{/each}
				</div>

				<div class="min-w-0">
					{@render section(m.view_charts_activity_fading(), m.view_charts_activity_fading_description())}
					{#each fading as friend (friend.userId)}
						<button type="button" class="group flex w-full cursor-pointer items-start gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent" onclick={() => userDialog.open(friend.userId)}>
							{@render rank(friend.rank)}
							<div class="min-w-0 flex-1">
								<div class="flex items-center gap-1.5">
									<span class="block max-w-[380px] truncate text-sm font-medium group-hover:underline">{friend.displayName}</span>
									<TrendingDown class="size-3 shrink-0 text-blue-400/50" />
									<span class="text-2xs text-blue-400/70 tabular-nums">-{dropPercent(friend)}%</span>
								</div>
								<div class="mt-0.5 text-xs text-muted-foreground">
									{timeToText(friend.timeMs)}
									<span class="text-muted-foreground/50">{m.view_charts_activity_fading_now()}</span>
									· {timeToText(friend.previousTimeMs)}
									<span class="text-muted-foreground/50">{m.view_charts_activity_fading_before()}</span>
								</div>
								{@render bar(friend.percent)}
							</div>
						</button>
					{:else}
						{@render nothing()}
					{/each}
				</div>
			</div>

			<div class="mx-auto mt-6 max-w-[1100px] pb-6 {isLoading ? 'opacity-60' : ''}">
				{@render section(m.view_charts_activity_best_time(), m.view_charts_activity_best_time_description())}
				{#if grid.peak > 0}
					<div bind:this={gridEl} class="min-w-0" style="width: 100%; height: 240px" role="img" aria-label={m.view_charts_activity_best_time_aria()}></div>
				{:else}
					<div class="{EMPTY_STATE} px-3 text-xs">{m.view_charts_activity_best_time_none()}</div>
				{/if}
			</div>
		{/if}
	</div>
{/if}
