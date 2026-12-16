<script lang="ts">
	import Icon from '#lib/components/common/icon.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import ImageIcon from '@lucide/svelte/icons/image';
	import InstanceActions from '#lib/components/instance/instance-actions.svelte';
	import InstanceInfo from '#lib/components/instance/instance-info.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import * as Popover from '#lib/components/ui/popover/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { imageSrc } from '#lib/api/links.js';
	import { imageViewer } from '#lib/content/image-viewer.svelte.js';
	import { exploreCard, type ExploreInstance } from '#lib/instances/explore-instances.js';
	import { instanceCatalog } from '#lib/instances/instance-launch.svelte.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { cn } from '#lib/utils.js';

	// The original's ExploreInstanceCard (upstream 0ab47294, c81158dc): an instance of a discover
	// shelf, drawn only from what the shelf's page carries and the friends already known. The Launch
	// and Invite buttons and the instance's info are the ones every instance row has; the info is
	// given the shelf's own instance, so no card asks VRChat about its instance.
	let { instance, friendNames = [] }: { instance: ExploreInstance; friendNames?: string[] } = $props();

	const card = $derived(exploreCard(instance, friendNames, instanceCatalog));
	let userIconsOpen = $state(false);

	const openWorld = () => userDialog.openWorld(instance.location);

	function openOwner() {
		if (card.ownerKind === 'group') userDialog.openGroup(instance.ownerId!);
		else if (card.ownerKind === 'user') userDialog.open(instance.ownerId!);
	}

	function openUserIcon(icon: string) {
		userIconsOpen = false;
		imageViewer.show(icon);
	}
</script>

<div class="flex min-w-0 flex-col overflow-hidden rounded-md border border-border text-sm">
	<button type="button" class="relative cursor-pointer" aria-label={instance.world?.name ?? instance.location} onclick={openWorld}>
		{#if instance.world?.thumbnailImageUrl}
			<img src={imageSrc(instance.world.thumbnailImageUrl)} alt={instance.world.name ?? ''} loading="lazy" class="aspect-video w-full object-cover" />
		{:else}
			<div class="flex aspect-video w-full items-center justify-center bg-muted"><ImageIcon class="size-6 text-muted-foreground" /></div>
		{/if}
	</button>

	<div class="flex min-w-0 flex-1 flex-col gap-1 p-2">
		<button type="button" class="cursor-pointer truncate text-left font-medium" title={instance.world?.name} onclick={openWorld}>{instance.world?.name}</button>
		<div class="flex min-w-0 flex-wrap items-center gap-2">
			<InstanceActions location={instance.location} />
			<InstanceInfo location={instance.location} given={instance} friendCount={card.friendCount} />
		</div>
		<div class="flex min-w-0 items-center gap-1.5 text-xs text-muted-foreground">
			{#if card.category}
				<Tooltip.Root delayDuration={300}>
					<Tooltip.Trigger>{#snippet child({ props })}<span {...props} class="inline-flex shrink-0 text-sm leading-none"><Icon name={card.category?.icon ?? ''} /></span>{/snippet}</Tooltip.Trigger>
					<Tooltip.Content side="top">{card.category.name}</Tooltip.Content>
				</Tooltip.Root>
			{/if}
			{#if card.region}<div class={cn('flags shrink-0', card.region)} title={card.regionTitle}></div>{/if}
			<span class="truncate">{card.accessTypeLabel}</span>
			{#if instance.dominantLanguage}
				<span class="shrink-0">·</span>
				<span class="shrink-0 uppercase">{instance.dominantLanguage}</span>
			{/if}
		</div>
		{#if instance.ownerName}
			<button
				type="button"
				class={cn('flex min-w-0 items-center gap-1.5 text-left text-xs text-muted-foreground', card.ownerKind && 'cursor-pointer hover:underline')}
				disabled={!card.ownerKind}
				onclick={openOwner}
			>
				{#if instance.ownerIconUrl}<img src={imageSrc(instance.ownerIconUrl)} alt="" loading="lazy" class="size-4 shrink-0 rounded-sm object-cover" />{/if}
				<span class="truncate">{instance.ownerName}</span>
			</button>
		{/if}
		{#if instance.displayName}
			<div class="truncate text-xs" title={instance.displayName}>{instance.displayName}</div>
		{/if}
		{#if card.userIcons.length}
			<Popover.Root bind:open={userIconsOpen}>
				<!-- The original shows the friends' names in a tooltip here; a native title says the same without a tooltip inside a popover trigger. -->
				<Popover.Trigger class="flex w-fit cursor-pointer items-center pt-0.5" title={friendNames.join('\n') || undefined}>
					<span class="flex -space-x-1.5">
						{#each card.userIcons as icon, index (index)}
							<img src={imageSrc(icon)} alt="" loading="lazy" class="size-5 rounded-full border-2 border-background object-cover" />
						{/each}
					</span>
					{#if card.hiddenUserCount > 0}<span class="ml-1 text-xs text-muted-foreground">+{card.hiddenUserCount}</span>{/if}
				</Popover.Trigger>
				<Popover.Content side="top" class="w-auto max-w-130 p-3">
					<div class="flex flex-col gap-3">
						<div class="flex flex-wrap gap-2">
							{#each card.visibleIcons as icon, index (index)}
								<button type="button" class="cursor-pointer hover:opacity-80" aria-label="View full image" onclick={() => openUserIcon(icon)}>
									<img src={imageSrc(icon)} alt="" class="size-24 rounded-full object-cover" />
								</button>
							{/each}
						</div>
						{#if friendNames.length}
							<div class="flex flex-col text-sm">
								<span class="font-medium">{m.dialog_user_info_instance_friends_tooltip()}</span>
								{#each friendNames as name, index (index)}<span>{name}</span>{/each}
							</div>
						{/if}
					</div>
				</Popover.Content>
			</Popover.Root>
		{/if}
		{#if card.vibes.length}
			<div class="flex flex-wrap gap-1">
				{#each card.vibes as vibe (vibe)}<Badge variant="secondary" class="px-1.5 py-0 text-[10px]">{vibe}</Badge>{/each}
			</div>
		{/if}
	</div>
</div>
