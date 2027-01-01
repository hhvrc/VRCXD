<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { OwnAvatar } from '#lib/api/types.js';
	import { avatarLayout, avatarWindow } from '#lib/content/avatar-grid.js';

	let { items, cardScale, cardSpacing, card }: {
		items: OwnAvatar[];
		cardScale: number;
		cardSpacing: number;
		card: Snippet<[OwnAvatar]>;
	} = $props();

	let viewport: HTMLDivElement;
	let width = $state(0);
	let height = $state(0);
	let scrollTop = $state(0);
	const layout = $derived(avatarLayout(items, width, cardScale, cardSpacing));
	const visible = $derived(avatarWindow(layout, scrollTop, height));

	// A filter may replace a long list with a handful of matches.
	$effect(() => {
		void items;
		viewport.scrollTop = 0;
		scrollTop = 0;
	});
</script>

<div data-avatar-grid class="min-h-0 overflow-auto py-2" bind:this={viewport} bind:clientHeight={height} onscroll={(e) => scrollTop = e.currentTarget.scrollTop}>
	<div class="p-1">
		<div class="relative" bind:clientWidth={width} style:height="{layout.height}px">
			{#if width > 0}
				<div
					class="grid p-1 absolute -inset-x-1 -mt-1"
					style:top="{visible.top}px"
					style:grid-template-columns="repeat({layout.columns}, {layout.cardWidth}px)"
					style:grid-template-rows={visible.heights.map((h) => h + 'px').join(' ')}
					style:gap="{layout.gap}px"
				>
					{#each items.slice(visible.start, visible.end) as item (item.avatar.id)}
						{@render card(item)}
					{/each}
				</div>
			{/if}
		</div>
	</div>
</div>
