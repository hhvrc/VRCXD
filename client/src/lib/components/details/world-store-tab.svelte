<script lang="ts" module>
	/** A listing's picture: its own URL, or the file its imageId names. */
	export function listingImageUrl(listing: { imageUrl?: string | null; imageId?: string | null }): string {
		if (listing.imageUrl) return listing.imageUrl;
		if (listing.imageId) return `https://api.vrchat.cloud/api/1/file/${listing.imageId}/1/`;
		return '';
	}

	export const commaNumber = (value: number | undefined | null) => (value ?? 0).toLocaleString('en-US');
</script>

<script lang="ts">
	import { TAB_PANE } from '#lib/details.js';
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import { api } from '#lib/api/client.js';
	import StoreListings, { type StoreListing } from '#lib/components/details/store-listings.svelte';
	import TabRefreshButton from '#lib/components/details/tab-refresh-button.svelte';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import { listingCanBePurchased, listingIsOwned, type StorePurchase } from '#lib/content/store-purchase.js';
	import { toast } from 'svelte-sonner';

	// The original's WorldDialogStoreTab: the listings in the world's store.
	let { path, storeId, accountPath, buyerId }: { path: string; storeId: string; accountPath: string; buyerId: string } = $props();

	type Listing = StoreListing;

	let listings = $state<Listing[]>([]);
	let purchases = $state<StorePurchase[]>([]);
	let credits = $state<number | null>(null);
	let loading = $state(false);
	let confirming = $state<Confirming | undefined>();

	export async function getWorldListings() {
		const forPath = path;
		listings = [];
		if (!storeId) return;
		loading = true;
		try {
			const next = await api.get<Listing[]>(`${forPath}/store`, { storeId });
			if (forPath === path) listings = next ?? [];
		} catch (err) {
			console.error(err);
		} finally {
			loading = false;
		}
	}

	async function loadPurchases() {
		try {
			const owned = await api.get<{ purchases: StorePurchase[]; balance: number | null }>(`${accountPath}/purchases/owned`);
			purchases = owned.purchases ?? [];
			credits = owned.balance ?? null;
		} catch (err) {
			console.error('Failed to load purchases', err);
		}
	}

	function purchaseListing(listing: Listing) {
		confirming = {
			get title() { return m.confirm_title(); },
			description: m.dialog_avatar_info_purchase_confirm({ name: listing.displayName ?? '', price: commaNumber(listing.priceTokens) }),
			run: async () => {
				confirming = undefined;
				try {
					await api.post(`${accountPath}/search/store/purchase`, { listingId: listing.id, totalPrice: listing.priceTokens ?? 0, quantity: 1 });
					toast.success(m.dialog_avatar_info_purchase_success());
				} catch (err) {
					console.error('Failed to purchase listing', err);
				} finally {
					await loadPurchases();
				}
			}
		};
	}

	// The original fetches whenever the tab is opened; the tab's content mounts each time it is.
	$effect(() => {
		void path;
		void storeId;
		untrack(getWorldListings);
		untrack(loadPurchases);
	});
</script>

<div class={TAB_PANE}>
	<div class="flex items-center gap-1">
		<TabRefreshButton label={m.dialog_world_actions_refresh()} {loading} onclick={getWorldListings} />
	</div>
	<StoreListings
		{listings}
		{loading}
		imageOf={listingImageUrl}
		price={commaNumber}
		isOwned={(listing) => listingIsOwned(listing, purchases, buyerId)}
		canPurchase={(listing) => listingCanBePurchased(listing.priceTokens, credits)}
		onpurchase={purchaseListing}>
		{#snippet image(src)}
			<ViewableImage {src} class="size-full" imageClass="size-full rounded-lg object-cover" />
		{/snippet}
	</StoreListings>
</div>

<ActionDialogs bind:confirming />
