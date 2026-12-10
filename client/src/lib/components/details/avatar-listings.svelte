<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { commaNumber } from '#lib/helpers/format.js';
	import { toastError } from '#lib/helpers/feedback.js';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { credits } from '#lib/content/credits.svelte.js';
	import { ensureOwnedPurchases, ownedPurchases, refreshOwnedPurchases } from '#lib/content/owned-purchases.svelte.js';
	import { listingImageUrl, ownership, purchaseConfirming } from '#lib/content/store-purchase.js';
	import { SECTION, PERSON_NAME, PERSON_SUBTEXT, CARD, PRICE, LISTING_IMAGE, LISTING_ROW } from '#lib/details.js';

	// The original's avatar Listings card (AvatarDialog.vue): the avatar's published listings, with
	// Buy, or Owned when one of your active purchases covers the listing or the avatar's product.
	type Listing = { listingId: string; displayName?: string; description?: string; priceTokens?: number; imageId?: string | null };

	let { accountPath, owner, listings, productId }: { accountPath: string; owner: string; listings: Listing[]; productId?: string | null } = $props();

	// The shared copy the original keeps in its user store, not read each time an avatar is opened.
	const owns = $derived(ownership(ownedPurchases(owner), owner));
	const balance = $derived(credits.get(owner) ?? null);
	let confirming = $state<Confirming | undefined>();

	// The avatar's listings own by listing id, or by the avatar's one product.
	const isListingOwned = (listing: Listing) => owns({ id: listing.listingId, productIds: productId ? [productId] : [] });
	const canPurchaseListing = (listing: Listing) => balance !== null && balance >= (listing.priceTokens ?? 0);

	$effect(() => {
		const account = owner;
		untrack(() => void ensureOwnedPurchases(account));
	});

	function purchaseListing(listing: Listing) {
		confirming = purchaseConfirming({ id: listing.listingId, displayName: listing.displayName }, listing.priceTokens ?? 0, {
			path: `${accountPath}/search/store/purchase`,
			close: () => (confirming = undefined),
			onError: toastError,
			settle: () => void refreshOwnedPurchases(owner)
		});
	}
</script>

<div class={CARD}>
	<div class="{SECTION} mb-2 border-b border-border pb-2">{m.dialog_avatar_info_listings()}</div>
	{#each listings as listing (listing.listingId)}
		<div class={LISTING_ROW}>
			<div class={LISTING_IMAGE}>
				<ViewableImage src={listingImageUrl({ imageId: listing.imageId })} class="size-full" imageClass="size-full rounded-lg object-cover" />
			</div>
			<div class="flex-1 overflow-hidden">
				<span class={PERSON_NAME}>{listing.displayName}</span>
				<span class={PRICE}>${commaNumber(listing.priceTokens)}V</span>
				<span class={PERSON_SUBTEXT} style="text-overflow: ellipsis; text-wrap: auto">{listing.description}</span>
			</div>
			<Button size="sm" variant="outline" class="ml-2 flex-none" disabled={isListingOwned(listing) || !canPurchaseListing(listing)} onclick={() => purchaseListing(listing)}>
				{isListingOwned(listing) ? m.view_tools_marketplace_owned() : m.view_tools_marketplace_buy()}
			</Button>
		</div>
	{/each}
</div>

<ActionDialogs bind:confirming />
