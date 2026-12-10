<script lang="ts">
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { toastError } from '#lib/helpers/feedback.js';
	import { m } from '#lib/paraglide/messages.js';
	import ArrowLeft from '@lucide/svelte/icons/arrow-left';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import ClearableInput from '#lib/components/common/clearable-input.svelte';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { accountPath, api } from '#lib/api/client.js';
	import { imageSrc } from '#lib/api/links.js';
	import { commaNumber, replaceBioSymbols } from '#lib/helpers/format.js';
	import { effectivePrice, type Listing } from '#lib/content/store-checks.js';
	import { listingImageUrl, ownership, purchaseConfirming, type StorePurchase } from '#lib/content/store-purchase.js';
	import { imageViewer } from '#lib/content/image-viewer.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { onLiveEvent } from '#lib/api/live.svelte.js';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import CosmeticPreviewCard from '#lib/components/cosmetics/cosmetic-preview-card.svelte';
	import { listingCosmetics } from '#lib/content/inventory.js';
	import { cosmetics } from '#lib/settings/cosmetics.svelte.js';

	// The original's VRChat Store tool (Tools/VRChatStore.vue with useStoreShelves.js): VRChat's
	// official store shelves, filtered by the search box, with Buy or Owned on each listing.
	type Json = Record<string, any>; // eslint-disable-line @typescript-eslint/no-explicit-any

	let searchText = $state('');
	let shelves = $state.raw<Json[]>([]);
	let purchases = $state.raw<StorePurchase[]>([]);
	let credits = $state<number | null>(null);
	let loading = $state(false);
	let purchasing = $state('');
	let isSupporter = $state(false);
	let confirming = $state<Confirming | undefined>();

	const account = $derived(vrchatAuth.ownerUserId);
	const path = (rest: string) => accountPath(account, `/search${rest}`);

	const isOwned = $derived(ownership(purchases, account ?? ''));
	const shownShelves = $derived.by((): Json[] => {
		const query = searchText.trim().toLowerCase();
		if (!query) return shelves;
		return shelves
			.map((shelf) => ({
				...shelf,
				listings: shelf.listings.filter((l: Json) => l.displayName.toLowerCase().includes(query) || l.subtitle?.toLowerCase().includes(query))
			}))
			.filter((shelf) => shelf.listings.length > 0);
	});

	async function loadStore() {
		if (!account) return;
		loading = true;
		try {
			const data = await api.get<{ shelves: Json[]; purchases: StorePurchase[]; balance: number | null }>(path('/store'));
			shelves = data.shelves.map((shelf) => ({
				...shelf,
				bannerImageId: shelf.shelfClientBannerImageId || shelf.shelfBackgroundImageId || '',
				logoImageId: shelf.shelfClientBannerImageId ? '' : shelf.shelfMobileLogoImageId || shelf.shelfMobileHeroBannerImageId || '',
				listings: (shelf.listings ?? [])
					.filter((l: Json) => l.active)
					.map((l: Json) => ({ ...l, displayName: replaceBioSymbols(l.displayName), description: replaceBioSymbols(l.description) }))
			}));
			purchases = data.purchases;
			credits = data.balance;
		} catch (err) {
			toastError(err);
		} finally {
			loading = false;
		}
	}

	$effect(() => {
		if (!account) return;
		void loadStore();
		api.get<{ tags?: string[] }>(`/1/users/${encodeURIComponent(account)}`).then(
			(me) => (isSupporter = me.tags?.includes('system_supporter') ?? false),
			() => (isSupporter = false)
		);
	});

	// The original's refreshOwnedItems: an inventory content-refresh (a bundle consumed, an item
	// bought) re-reads the purchases, at most every 5 seconds, so Owned stays right.
	$effect(() => {
		let timer: ReturnType<typeof setTimeout> | undefined;
		const stop = onLiveEvent((event) => {
			if (event.event.case !== 'contentRefresh' || event.event.value.contentType !== 'inventory' || event.event.value.accountId !== account) return;
			if (!shelves.length || timer) return;
			timer = setTimeout(() => {
				timer = undefined;
				void loadStore();
			}, 5000);
		});
		return () => {
			stop();
			clearTimeout(timer);
		};
	});

	const fileImage = (fileId: string) => imageSrc(`https://api.vrchat.cloud/api/1/file/${fileId}/1/`);

	function daysLeft(listing: Json): number | null {
		const expireTime = Date.parse(listing.whenToExpire);
		if (!Number.isFinite(expireTime) || expireTime <= Date.now()) return null;
		return Math.ceil((expireTime - Date.now()) / 86400000);
	}

	function listingPrice(listing: Json): string {
		if (!listing.priceTokens) return m.view_tools_marketplace_free();
		const base = `${commaNumber(listing.priceTokens)}V`;
		if (listing.vrcPlusDiscountPrice == null || listing.vrcPlusDiscountPrice === listing.priceTokens) return base;
		return `${base} · ${m.view_tools_marketplace_vrc_plus_price({ price: `${commaNumber(listing.vrcPlusDiscountPrice)}V` })}`;
	}

	const payable = (listing: Listing): number => effectivePrice(listing, isSupporter);
	const canBuy = (listing: Listing) => !purchasing && credits !== null && credits >= payable(listing);

	function buy(listing: Listing) {
		confirming = purchaseConfirming(listing, payable(listing), {
			path: path('/store/purchase'),
			close: () => (confirming = undefined),
			start: () => (purchasing = listing.id),
			onError: toastError,
			settle: () => {
				purchasing = '';
				return loadStore();
			}
		});
	}
</script>

<svelte:head><title>{m.view_tools_marketplace_vrchat_store()} · VRCXD</title></svelte:head>

<Tooltip.Provider>
	<div class="flex h-full flex-col overflow-hidden p-4">
		<div class="ml-2 flex items-center gap-2">
			<Button variant="ghost" size="sm" class="mr-3" href="/tools"><ArrowLeft class="size-4" />{m.nav_tooltip_tools()}</Button>
			<span class="text-lg font-semibold">{m.view_tools_marketplace_vrchat_store()}</span>
		</div>

		{#if !account}
			<p class="mt-2 ml-2 text-xs text-muted-foreground">{m.view_tools_login()}</p>
		{:else}
			<div class="my-2 flex shrink-0 items-center justify-end gap-2">
				<ClearableInput class="w-[200px]" bind:value={searchText} placeholder={m.view_tools_marketplace_search_placeholder()} />
				{#if credits !== null}<span class="text-sm text-muted-foreground">{m.view_tools_marketplace_credits({ credits: commaNumber(credits) })}</span>{/if}
				<RefreshButton label={m.view_tools_marketplace_refresh_tooltip()} hint="tooltip" {loading} onclick={loadStore} />
			</div>

			<div class="min-h-0 flex-1 overflow-y-auto">
				{#if loading && !shownShelves.length}
					<div class="flex h-full items-center justify-center"><Spinner class="text-2xl" /></div>
				{:else if shownShelves.length > 0}
					{#each shownShelves as shelf (shelf.id)}
						<div class="mb-6">
							{#if shelf.bannerImageId}
								<div class="relative mb-3 overflow-hidden rounded-lg">
									<img src={fileImage(shelf.bannerImageId)} alt="" loading="lazy" class="max-h-60 w-full object-cover" />
									{#if shelf.logoImageId}
										<img src={fileImage(shelf.logoImageId)} alt="" loading="lazy" class="absolute top-2 left-4 h-[calc(100%-4rem)] max-w-[50%] object-contain object-left drop-shadow-lg" />
									{/if}
									{#if shelf.shelfTitle}
										<div class="absolute inset-x-0 bottom-0 flex items-center gap-3 bg-linear-to-t from-black/80 to-transparent p-4 pt-12 text-lg font-semibold text-white">
											{#if shelf.shelfIconImageId}<img src={fileImage(shelf.shelfIconImageId)} alt="" loading="lazy" class="size-10 rounded object-contain drop-shadow" />{/if}
											<span class="drop-shadow">{shelf.shelfTitle}</span>
										</div>
									{/if}
								</div>
							{:else if shelf.shelfTitle}
								<div class="mb-2 flex items-center gap-2 font-medium">
									{#if shelf.shelfIconImageId}<img src={fileImage(shelf.shelfIconImageId)} alt="" loading="lazy" class="size-6 rounded object-contain" />{/if}
									<span>{shelf.shelfTitle}</span>
								</div>
							{/if}
							{#if shelf.shelfDescription}<div class="mb-2 text-sm text-muted-foreground">{shelf.shelfDescription}</div>{/if}
							{#if shelf.listings.length > 0}
								<div class="grid grid-cols-[repeat(auto-fill,minmax(180px,1fr))] gap-3">
									{#each shelf.listings as listing (listing.id)}
										{@const image = listingImageUrl(listing)}
										{@const days = daysLeft(listing)}
										{@const sells = listingCosmetics(listing as Listing, cosmetics.all())}
										<div class="overflow-hidden rounded-lg border p-3">
											<div class="relative">
												{#if days !== null}
													<Badge variant="outline" class="absolute top-2 right-2 border-transparent bg-black/50 text-white/90 backdrop-blur-sm">{m.view_tools_marketplace_days_left({ days })}</Badge>
												{/if}
												{#if image}
													<!-- Upstream 71e5dce7: a hover over a cosmetic's listing previews it on the user's own card. -->
													<HoverCard.Root openDelay={300} closeDelay={0}>
														<HoverCard.Trigger>
															{#snippet child({ props })}
																<button {...props} type="button" class="block w-full cursor-pointer" aria-label={listing.displayName} onclick={() => imageViewer.show(imageSrc(image))}>
																	<img src={imageSrc(image)} alt={listing.displayName} loading="lazy" class="aspect-square w-full rounded-lg object-cover" />
																</button>
															{/snippet}
														</HoverCard.Trigger>
														{#if sells.length}
															<HoverCard.Content side="right" class="w-auto overflow-hidden rounded-[15px] p-0"><CosmeticPreviewCard items={sells} /></HoverCard.Content>
														{/if}
													</HoverCard.Root>
												{/if}
											</div>
											<Tooltip.Root>
												<Tooltip.Trigger class="mt-2 line-clamp-2 block w-full text-left text-sm font-medium break-words">{listing.displayName}</Tooltip.Trigger>
												<Tooltip.Content side="top" class="max-w-80">{listing.description}</Tooltip.Content>
											</Tooltip.Root>
											<p class="line-clamp-1 text-xs text-muted-foreground">{listing.subtitle}</p>
											<p class="line-clamp-1 text-xs text-muted-foreground">{listingPrice(listing)}</p>
											<Button size="sm" variant="outline" class="mt-1 w-full" disabled={isOwned(listing) || !canBuy(listing)} onclick={() => buy(listing)}>
												{#if purchasing === listing.id}<Spinner />{/if}
												{isOwned(listing) ? m.view_tools_marketplace_owned() : m.view_tools_marketplace_buy()}
											</Button>
										</div>
									{/each}
								</div>
							{/if}
						</div>
					{/each}
				{:else}
					<div class="flex h-full items-center justify-center text-sm text-muted-foreground">{m.common_no_data()}</div>
				{/if}
			</div>
		{/if}
	</div>
</Tooltip.Provider>

<ActionDialogs bind:confirming />
