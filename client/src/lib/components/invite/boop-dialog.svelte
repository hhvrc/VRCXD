<script lang="ts">
	import { SMALL_DIALOG } from '#lib/styles.js';
	import { m } from '#lib/paraglide/messages.js';
	import EmojiImage from '#lib/components/tools/emoji-image.svelte';
	import OptionPicker from '#lib/components/common/option-picker.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { accountPath, api } from '#lib/api/client.js';
	import { imageSrc } from '#lib/api/links.js';
	import { emojiId, photonEmojis } from '#lib/instances/photon-emojis.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { shownImages, type InventoryImage } from '#lib/content/inventory.js';
	import { inventorySettings } from '#lib/content/inventory-settings.svelte.js';

	// The original's SendBoopDialog, opened from a user's pop-up or by replying to a boop: a searchable
	// default emoji, or for VRC+ supporters one of their own uploaded emojis. Picking either replaces
	// the other, and picking the chosen one again clears it. Since upstream 71e5dce7 the emojis come
	// from the inventory, VRChat's own shown along with the user's when "Show VRChat emojis" is on
	// (the same setting as the Inventory page's), and a boop sends the emoji's file id.
	// `bulk` is set when the boop goes to several at once: who gets it, said before it is sent.
	let { open = $bindable(false), name, bulk, onsend }: { open?: boolean; name: string; bulk?: string; onsend: (emojiId: string) => void } = $props();

	let emoji = $state('');
	// The original keeps its emoji table for the session; so does this.
	let ownEmojis = $state.raw<InventoryImage[]>([]);
	let loadedFor = '';

	const options = photonEmojis.map((emojiName) => ({ value: emojiId(emojiName), label: emojiName, section: 'Default Emojis' }));
	const isVrcPlus = $derived(!!sidebarData.me?.isVrcPlus);
	const shownEmojis = $derived(shownImages(ownEmojis, inventorySettings.showVrcEmojis.value));

	$effect(() => {
		if (!open) return;
		emoji = '';
		const account = vrchatAuth.ownerUserId;
		if (!isVrcPlus || !account || loadedFor === account) return;
		loadedFor = account;
		// Another account's emojis are not this one's to send.
		ownEmojis = [];
		api.get<InventoryImage[]>(accountPath(account, '/gallery/items/emoji')).then(
			(items) => {
				if (loadedFor === account) ownEmojis = items.filter((item) => item.fileId && item.imageUrl);
			},
			() => {
				if (loadedFor === account) loadedFor = '';
			}
		);
	});
</script>

<Dialog.Root bind:open>
	<Dialog.Content class={[SMALL_DIALOG, 'max-h-[85dvh] grid-cols-1 overflow-y-auto']} showCloseButton={false}>
		<Dialog.Header>
			<Dialog.Title>{m.dialog_user_actions_send_boop()}</Dialog.Title>
			<Dialog.Description class={bulk ? 'wrap-anywhere whitespace-pre-line' : 'truncate'}>{bulk || name}</Dialog.Description>
		</Dialog.Header>
		<OptionPicker {options} bind:values={() => (emoji ? [emoji] : []), (values) => (emoji = values[0] ?? '')} placeholder={m.dialog_boop_dialog_select_default_emoji()} />
		{#if isVrcPlus}
			<label class="inline-flex items-center gap-2 text-sm"><input type="checkbox" class="accent-primary" bind:checked={inventorySettings.showVrcEmojis.value} />{m.dialog_gallery_icons_show_vrc_emojis()}</label>
		{/if}
		{#if isVrcPlus && shownEmojis.length}
			<div class="-m-1 grid max-h-[60vh] grid-cols-[repeat(auto-fill,minmax(88px,1fr))] gap-2 overflow-y-auto p-1">
				{#each shownEmojis as image (image.id)}
					<button
						type="button"
						class={['flex aspect-square cursor-pointer items-center justify-center rounded-md border p-0.5 transition-colors', image.fileId === emoji ? 'border-primary' : 'border-transparent hover:bg-accent']}
						aria-label={image.name || m.dialog_gallery_icons_emoji()}
						aria-pressed={image.fileId === emoji}
						onclick={() => (emoji = image.fileId!)}
					>
						<EmojiImage url={imageSrc(image.imageUrl) ?? image.imageUrl} frames={image.frames} fps={image.framesOverTime} loopStyle={image.loopStyle} class="size-full rounded-md" />
					</button>
				{/each}
			</div>
		{/if}
		<Dialog.Footer>
			<Button variant="secondary" size="sm" class="mr-2" onclick={() => (open = false)}>{m.dialog_boop_dialog_cancel()}</Button>
			<Button
				size="sm"
				onclick={() => {
					// A second click while the dialog closes sends nothing. Closing comes last, since
					// whoever opened it may then forget who the boop was for.
					if (!open) return;
					onsend(emoji);
					open = false;
				}}>{m.dialog_boop_dialog_send()}</Button
			>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
