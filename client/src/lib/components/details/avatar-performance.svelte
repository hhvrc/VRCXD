<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import Apple from '@lucide/svelte/icons/apple';
	import Monitor from '@lucide/svelte/icons/monitor';
	import Smartphone from '@lucide/svelte/icons/smartphone';
	import { Button } from '#lib/components/ui/button/index.js';
	import { CARD, NONE, SECTION } from '#lib/details.js';
	import { avatarPerformanceRows, formatStat, rankLabel, RANKS, statLabel, type PerformanceRank } from '#lib/content/avatar-performance.js';
	import type { FileAnalysis } from '#lib/content/file-analysis.js';

	// VRCXD's own: the stats of VRChat's file analysis, which the original only prints as JSON, beside
	// the limits of VRChat's Avatar Performance Ranking System for the platform of each bundle.
	let { fileAnalysis }: { fileAnalysis: Record<string, FileAnalysis> } = $props();

	const PLATFORMS = [
		{ platform: 'standalonewindows', colour: 'pc', Icon: Monitor, title: m.dialog_avatar_info_pc_performance },
		{ platform: 'android', colour: 'quest', Icon: Smartphone, title: m.dialog_avatar_info_android_performance },
		{ platform: 'ios', colour: 'ios', Icon: Apple, title: m.dialog_avatar_info_ios_performance }
	];
	// The traffic-light colours the friend status dots already use.
	const RANK_CLASS: Record<PerformanceRank, string> = {
		Excellent: 'text-status-online',
		Good: 'text-status-online',
		Medium: 'text-status-askme',
		Poor: 'text-status-busy',
		VeryPoor: 'font-semibold text-status-busy'
	};

	const tables = $derived(PLATFORMS.map((entry) => ({ ...entry, rows: avatarPerformanceRows(fileAnalysis[entry.platform], entry.platform) })).filter((entry) => entry.rows.length > 0));
	let chosen = $state('');
	const shown = $derived(tables.find((entry) => entry.platform === chosen) ?? tables[0]);
</script>

{#if shown}
	<div class={CARD}>
		<div class="{SECTION} flex items-center justify-between gap-2 border-b border-muted-foreground/20 pb-2">
			<span>{shown.title()}</span>
			{#if tables.length > 1}
				<div class="flex gap-1">
					{#each tables as { platform, colour, Icon, title } (platform)}
						<Button size="icon-sm" variant={platform === shown.platform ? 'secondary' : 'ghost'} title={title()} aria-label={title()} aria-pressed={platform === shown.platform} onclick={() => (chosen = platform)}>
							<Icon class="text-platform-{colour}" />
						</Button>
					{/each}
				</div>
			{/if}
		</div>
		<div class="overflow-x-auto">
			<table class="w-full border-collapse tabular-nums">
				<thead>
					<tr class="text-muted-foreground">
						<th class="py-1.5 pr-2 text-left font-medium">{m.dialog_avatar_performance_stat()}</th>
						<th class="px-2 py-1.5 text-right font-medium">{m.dialog_avatar_performance_value()}</th>
						<th class="px-2 py-1.5 text-left font-medium">{m.dialog_avatar_performance_rank()}</th>
						{#each RANKS.slice(0, 4) as rank (rank)}
							<th class="px-2 py-1.5 text-right font-medium">{rankLabel(rank)}</th>
						{/each}
					</tr>
				</thead>
				<tbody>
					{#each shown.rows as row (row.stat)}
						<tr class="border-t border-muted-foreground/10" data-stat={row.stat} data-rank={row.rank}>
							<td class="py-1 pr-2">{statLabel(row.stat)}</td>
							<td class="px-2 py-1 text-right {row.rank ? RANK_CLASS[row.rank] : ''}">{formatStat(row.kind, row.value)}</td>
							{#if row.rank && row.limits}
								<td class="px-2 py-1 {RANK_CLASS[row.rank]}">{rankLabel(row.rank)}</td>
								{#each row.limits as limit, index (index)}
									<td class="px-2 py-1 text-right text-muted-foreground">{formatStat(row.kind, limit)}</td>
								{/each}
							{:else}
								<td class="px-2 py-1 text-muted-foreground" colspan="5" title={m.dialog_avatar_performance_not_ranked()}>{NONE}</td>
							{/if}
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	</div>
{/if}
