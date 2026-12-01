<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import CalendarClock from '@lucide/svelte/icons/calendar-clock';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import DataTableEmpty from '#lib/components/common/data-table-empty.svelte';
	import ExploreEvents from '#lib/components/explore/explore-events.svelte';
	import ExploreInstanceCard from '#lib/components/explore/explore-instance-card.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Card from '#lib/components/ui/card/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as Tabs from '#lib/components/ui/tabs/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { friendNamesByLocation, shelfTitle, type ExploreEvent, type ExploreInstance } from '#lib/instances/explore-instances.js';
	import { exploreInstances as explore } from '#lib/instances/explore-instances.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';

	// The original's ExploreInstances view (upstream 0ab47294): VRChat's discover shelves. A shelf
	// of instances is a tab; a shelf of events is a button beside the tabs. What they hold is read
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
</script>

<svelte:head>
	<title>{m.nav_tooltip_explore_instances()} · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	{#if !vrchatAuth.ownerUserId}
		<Card.Root>
			<Card.Header>
				<Card.Description>Log in to VRChat to explore instances.</Card.Description>
			</Card.Header>
		</Card.Root>
	{:else}
		<div class="flex h-full min-h-0 flex-col overflow-hidden">
			<div class="mb-2 flex min-w-0 shrink-0 items-start gap-2 px-0.5 pt-2">
				{#if explore.shelves.length}
					<Tabs.Root value={explore.isEventShelfActive ? '' : explore.activeShelfId} onValueChange={(id) => explore.selectShelf(id)} class="min-w-0 flex-1 gap-0">
						<Tabs.List class="h-auto max-w-full flex-wrap justify-start">
							{#each explore.instanceShelves as entry (entry.shelf.id)}
								<Tabs.Trigger value={entry.shelf.id} class="flex-none">{entry.shelf.data?.title}</Tabs.Trigger>
							{/each}
						</Tabs.List>
					</Tabs.Root>
				{:else}
					<span class="ml-2 flex-1 text-lg font-semibold">{m.nav_tooltip_explore_instances()}</span>
				{/if}
				{#each explore.eventShelves as entry (entry.shelf.id)}
					<Button size="sm" variant={explore.activeShelfId === entry.shelf.id ? 'default' : 'outline'} class="shrink-0" onclick={() => explore.selectShelf(entry.shelf.id)}>
						<CalendarClock />
						{shelfTitle(entry)}
					</Button>
				{/each}
				<Button
					class="shrink-0 rounded-full"
					size="icon-sm"
					variant="ghost"
					disabled={busy}
					title={m.view_explore_instances_refresh_tooltip()}
					aria-label={m.view_explore_instances_refresh_tooltip()}
					onclick={() => explore.refresh()}
				>
					{#if busy}<Spinner />{:else}<RefreshCw />{/if}
				</Button>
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
