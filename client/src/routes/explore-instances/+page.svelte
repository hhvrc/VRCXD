<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import CalendarClock from '@lucide/svelte/icons/calendar-clock';
	import ChevronLeft from '@lucide/svelte/icons/chevron-left';
	import ChevronRight from '@lucide/svelte/icons/chevron-right';
	import DataTableEmpty from '#lib/components/common/data-table-empty.svelte';
	import ExploreEvents from '#lib/components/explore/explore-events.svelte';
	import ExploreInstanceCard from '#lib/components/explore/explore-instance-card.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { horizontalScroll, pageStep, type ScrollEdges } from '#lib/helpers/horizontal-scroll.js';
	import { friendNamesByLocation, shelfTitle, type ExploreEvent, type ExploreInstance } from '#lib/instances/explore-instances.js';
	import { exploreInstances as explore } from '#lib/instances/explore-instances.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';

	// The original's ExploreInstances view (upstream 0ab47294): VRChat's discover shelves. A shelf
	// of instances is a pill in one row that scrolls sideways (upstream 355fd3c2); a shelf of events
	// is a button beside the row. What they hold is read
	// from VRChat when asked for (opening a shelf, Refresh, Load more) and is not live. Which friends
	// are in a listed instance comes from the friend list the sidebar keeps (sidebarData).
	const friendNames = $derived(friendNamesByLocation(sidebarData.friends));
	const active = $derived(explore.activeShelf);
	const busy = $derived(explore.isLoading || !!active?.isLoading);

	// The shelves are read once for the account, the original's onMounted and onActivated; what the
	// read itself changes must not start it again.
	$effect(() => {
		if (vrchatAuth.ownerUserId) untrack(() => explore.ensureLoaded());
	});

	let shelfScroller = $state<HTMLDivElement>();
	let edges = $state<ScrollEdges>({ left: false, right: false });
	const hasShelfOverflow = $derived(edges.left || edges.right);

	function scrollShelves(direction: 1 | -1) {
		shelfScroller?.scrollBy({ left: pageStep(shelfScroller.clientWidth, direction), behavior: 'smooth' });
	}

	// The picked shelf is brought into view, as upstream's scrollActiveShelfIntoView.
	$effect(() => {
		void explore.activeShelfId;
		const row = shelfScroller;
		queueMicrotask(() => row?.querySelector('[aria-pressed="true"]')?.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'smooth' }));
	});
</script>

<svelte:head>
	<title>{m.nav_tooltip_explore_instances()} · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	{#if !vrchatAuth.ownerUserId}
		<LoginRequired>{m.view_explore_instances_login()}</LoginRequired>
	{:else}
		<div class="flex h-full min-h-0 flex-col overflow-hidden">
			<div class="mb-2 flex min-w-0 shrink-0 items-center gap-2 px-0.5 pt-2">
				{#if explore.shelves.length}
					<div class="flex min-w-0 flex-1 items-center gap-1">
						{#if hasShelfOverflow}
							<Button variant="ghost" size="icon-sm" class="shrink-0 rounded-full text-muted-foreground disabled:text-muted-foreground/30" aria-label={m.common_tabs_scroll_left()} disabled={!edges.left} onclick={() => scrollShelves(-1)}><ChevronLeft /></Button>
						{/if}
						<div bind:this={shelfScroller} use:horizontalScroll={(e) => (edges = e)} role="group" class="flex min-w-0 flex-1 gap-1.5 overflow-x-auto [scrollbar-width:none]">
							{#each explore.instanceShelves as entry (entry.shelf.id)}
								{@const selected = explore.activeShelfId === entry.shelf.id}
								<Button size="sm" variant={selected ? 'default' : 'outline'} aria-pressed={selected} class={['h-7 shrink-0 rounded-full px-3', selected && 'border border-transparent']} onclick={() => explore.selectShelf(entry.shelf.id)}>{shelfTitle(entry)}</Button>
							{/each}
						</div>
						{#if hasShelfOverflow}
							<Button variant="ghost" size="icon-sm" class="shrink-0 rounded-full text-muted-foreground disabled:text-muted-foreground/30" aria-label={m.common_tabs_scroll_right()} disabled={!edges.right} onclick={() => scrollShelves(1)}><ChevronRight /></Button>
						{/if}
					</div>
				{:else}
					<span class="ml-2 flex-1 text-lg font-semibold">{m.nav_tooltip_explore_instances()}</span>
				{/if}
				{#each explore.eventShelves as entry (entry.shelf.id)}
					{@const selected = explore.activeShelfId === entry.shelf.id}
					<Button size="sm" variant={selected ? 'default' : 'outline'} aria-pressed={selected} class={['h-7 shrink-0 rounded-full px-3', selected && 'border border-transparent']} onclick={() => explore.selectShelf(entry.shelf.id)}>
						<CalendarClock />
						{shelfTitle(entry)}
					</Button>
				{/each}
				<RefreshButton class="shrink-0" label={m.view_explore_instances_refresh_tooltip()} hint="title" loading={busy} onclick={() => explore.refresh()} />
			</div>

			<div class="min-h-0 flex-1 overflow-x-hidden overflow-y-auto">
				{#if explore.isLoading && !explore.shelves.length}
					<div class="flex h-full items-center justify-center"><Spinner class="size-6" /></div>
				{:else if active}
					{#if active.shelf.data?.subtitle}
						<div class="mb-2 text-sm text-muted-foreground">{active.shelf.data.subtitle}</div>
					{/if}

					{#if active.isLoading && !active.items.length}
						<div class="flex justify-center py-10"><Spinner class="size-6" /></div>
					{:else if active.error}
						<div class="text-sm text-muted-foreground">{m.view_explore_instances_load_failed()}</div>
					{:else if !active.items.length}
						<div class="text-sm text-muted-foreground">{m.view_explore_instances_no_results()}</div>
					{:else if explore.isEventShelfActive}
						<ExploreEvents events={active.items as ExploreEvent[]} onfollow={(event) => explore.followEvent(active, event)} />
					{:else}
						<div class="grid gap-2" style="grid-template-columns: repeat(auto-fill, minmax(190px, 1fr))">
							{#each active.items as ExploreInstance[] as instance (instance.id)}
								<ExploreInstanceCard {instance} friendNames={friendNames.get(instance.location)} />
							{/each}
						</div>
					{/if}

					{#if active.nextCursor}
						<div class="mt-3 flex justify-center">
							<Button size="sm" variant="outline" disabled={active.isLoading} onclick={() => explore.loadShelfContent(active, { append: true })}>
								{#if active.isLoading}<Spinner />{/if}
								{m.view_explore_instances_load_more()}
							</Button>
						</div>
					{/if}
				{:else}
					<DataTableEmpty type="nodata" />
				{/if}
			</div>
		</div>
	{/if}
</Tooltip.Provider>
