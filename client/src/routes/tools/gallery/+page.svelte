<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { Latest } from '#lib/helpers/latest.js';
	import { browser } from '$app/env';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { imageSrc, userHref, worldHref } from '#lib/api/links.js';
	import ArchiveRestore from '@lucide/svelte/icons/archive-restore';
	import ArrowLeft from '@lucide/svelte/icons/arrow-left';
	import Check from '@lucide/svelte/icons/check';
	import Gift from '@lucide/svelte/icons/gift';
	import LayoutGrid from '@lucide/svelte/icons/layout-grid';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Star from '@lucide/svelte/icons/star';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import Upload from '@lucide/svelte/icons/upload';
	import X from '@lucide/svelte/icons/x';
	import { onMount } from 'svelte';
	import { onLiveEvent } from '#lib/api/live.svelte.js';
	import { page } from '$app/state';
	import ImageCropDialog from '#lib/components/tools/image-crop-dialog.svelte';
	import EmojiImage from '#lib/components/tools/emoji-image.svelte';
	import GalleryUploadDialog from '#lib/components/tools/gallery-upload-dialog.svelte';
	import ItemSlotsDialog from '#lib/components/tools/item-slots-dialog.svelte';
	import CosmeticPreviewCard from '#lib/components/cosmetics/cosmetic-preview-card.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import * as Tabs from '#lib/components/ui/tabs/index.js';
	import { api, ApiError } from '#lib/api/client.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { fitImage, fitPrint, imageFileProblem, isImageType } from '#lib/content/image-upload.js';
	import { emojiUploadFields, localAsUtc, printTimestamp, type EmojiOptions, type UploadKind } from '#lib/content/gallery-upload.js';
	import {
		canDeleteImage,
		inventoryTypeOptions,
		isNewItem,
		previewCosmetics,
		shownImages,
		ugcCount,
		type InventoryImage,
		type InventoryItem
	} from '#lib/content/inventory.js';
	import { inventorySettings } from '#lib/content/inventory-settings.svelte.js';
	import { cosmetics } from '#lib/settings/cosmetics.svelte.js';
	import { vrchatAuth, ownPath } from '#lib/api/vrchat-auth.svelte.js';

	// The original's Gallery.vue: photos, icons, emojis, stickers, prints and inventory. Since
	// upstream 71e5dce7 emojis and stickers come from the inventory (the user's and VRChat's), are
	// uploaded through one dialog with prints, and arranged into VRChat's radial slots; the
	// Inventory tab filters by type and archived, marks new items and previews cosmetics.

	type UserFile = { id: string; name: string | null; animationStyle: string | null; frames: number | null; framesOverTime: number | null; loopStyle: string | null; url: string | null };
	type ImageKind = 'emoji' | 'sticker';
	type Print = { id: string; authorId: string | null; authorName: string | null; note: string | null; worldId: string | null; worldName: string | null; createdAt: string | null; timestamp: string | null; files: { image: string | null } | null };
	type GalleryInfo = { limits: { gallery: number; icons: number; emoji: number; stickers: number; prints: number }; isSupporter: boolean; userIcon: string | null; currentAvatarImageUrl: string | null };
	type FileTab = 'gallery' | 'icon';

	const path = ownPath;

	let activeTab = $state((browser && page.url.searchParams.get('tab')) || 'gallery');
	let info = $state<GalleryInfo | null>(null);
	let files = $state<Record<FileTab, UserFile[]>>({ gallery: [], icon: [] });
	let images = $state<Record<ImageKind, InventoryImage[]>>({ emoji: [], sticker: [] });
	let imagesLoading = $state<Record<ImageKind, boolean>>({ emoji: false, sticker: false });
	let prints = $state<Print[]>([]);
	let favoritePrints = $state<string[]>([]);
	let inventory = $state<InventoryItem[]>([]);
	let inventoryLoading = $state(false);
	let inventoryFilter = $state('all');
	let inventoryArchived = $state(false);
	// Every type seen in an unfiltered list, so choosing one type keeps the others to choose from.
	let knownTypes = $state.raw(new Map<string, string>());
	const inventoryRequest = new Latest();
	let message = $state('');
	let pendingUploads = $state(0);

	let printNote = $state('');
	let printCropBorder = $state(true);
	let uploadOpen = $state(false);
	let uploadKind = $state<UploadKind>('emoji');
	let uploadPicked = $state<File | null>(null);
	let slotsOpen = $state(false);
	let slotsKind = $state<ImageKind>('emoji');

	let cropOpen = $state(false);
	let cropFile = $state<File | null>(null);
	let cropAspect = $state(4 / 3);
	let cropUpload: (blob: Blob) => Promise<void> = async () => {};

	let redeemOpen = $state(false);
	let redeemCode = $state('');

	const isUploading = $derived(pendingUploads > 0);
	const canUpload = $derived(Boolean(info?.isSupporter) && !isUploading);
	const inventoryTypes = $derived(inventoryTypeOptions(inventory, knownTypes));
	const inventoryFilterLabel = $derived(inventoryFilter === 'all' ? m.dialog_gallery_icons_all_types() : (inventoryTypes.find((t) => t.value === inventoryFilter)?.label ?? inventoryFilter));
	const shownEmojis = $derived(shownImages(images.emoji, inventorySettings.showVrcEmojis.value));
	const shownStickers = $derived(shownImages(images.sticker, inventorySettings.showVrcStickers.value));

	const fileId = (value: string | null | undefined) => /file_[0-9A-Za-z-]+/.exec(value ?? '')?.[0] ?? '';
	const fail = (err: unknown) => (message = ApiError.from(err).message);

	async function refreshFiles(tag: FileTab) {
		try {
			files[tag] = await api.get<UserFile[]>(path(`/gallery/files/${tag}`));
		} catch (err) {
			fail(err);
		}
	}

	async function refreshPrints() {
		try {
			const result = await api.get<{ prints: Print[]; favorites: string[] }>(path('/gallery/prints'));
			prints = result.prints;
			favoritePrints = result.favorites;
		} catch (err) {
			fail(err);
		}
	}

	/** refreshEmojiTable and refreshStickerTable: every one in the inventory, the user's and VRChat's. */
	async function refreshImages(kind: ImageKind) {
		imagesLoading[kind] = true;
		try {
			images[kind] = await api.get<InventoryImage[]>(path(`/gallery/items/${kind}`));
		} catch (err) {
			fail(err);
		} finally {
			imagesLoading[kind] = false;
		}
	}

	/** refreshInventoryTab: the items of the chosen type, archived or not; a newer request wins. */
	async function refreshInventory() {
		const current = inventoryRequest.start();
		const type = inventoryFilter;
		inventoryLoading = true;
		try {
			const query = new URLSearchParams({ archived: String(inventoryArchived) });
			if (type !== 'all') query.set('type', type);
			const items = await api.get<InventoryItem[]>(path(`/inventory?${query}`));
			if (!current()) return;
			inventory = items;
			if (type === 'all') knownTypes = new Map(inventoryTypeOptions(items, knownTypes).map((o) => [o.value, o.label]));
		} catch (err) {
			if (current()) fail(err);
		} finally {
			if (current()) inventoryLoading = false;
		}
	}

	// The original's watch on the tab's filters.
	let filtersShown = '';
	$effect(() => {
		const filters = `${inventoryFilter}:${inventoryArchived}`;
		if (!vrchatAuth.ownerUserId || filters === filtersShown) return;
		const first = !filtersShown;
		filtersShown = filters;
		if (!first) void refreshInventory();
	});

	/** markInventoryItemSeen: the first hover over a New item tells VRChat it has been seen. */
	async function markSeen(item: InventoryItem) {
		if (!isNewItem(item)) return;
		item.isSeen = true;
		try {
			await api.put(path(`/inventory/${encodeURIComponent(item.id)}/seen`));
		} catch (err) {
			item.isSeen = false;
			fail(err);
		}
	}

	async function setArchived(item: InventoryItem, archived: boolean) {
		try {
			await api.put(path(`/inventory/${encodeURIComponent(item.id)}/archived`), { archived });
			inventory = inventory.filter((i) => i.id !== item.id);
			message = archived ? m.dialog_gallery_icons_archived() : m.dialog_gallery_icons_unarchived();
		} catch (err) {
			fail(err);
		}
	}

	// The original's websocket content-refresh: VRChat says a kind of content changed, so the open
	// gallery reloads that tab (stickers and the print the game just created are left alone, as there).
	onMount(() =>
		onLiveEvent((event) => {
			if (event.event.case !== 'contentRefresh' || event.event.value.accountId !== vrchatAuth.ownerUserId) return;
			const { contentType, actionType } = event.event.value;
			if (contentType === 'icon' || contentType === 'gallery') void refreshFiles(contentType);
			else if (contentType === 'emoji') void refreshImages('emoji');
			else if (contentType === 'print' && actionType !== 'created') void refreshPrints();
			else if (contentType === 'inventory') void refreshInventory();
		})
	);

	onMount(async () => {
		if (!vrchatAuth.ownerUserId) {
			message = m.view_tools_login();
			return;
		}
		try {
			info = await api.get<GalleryInfo>(path('/gallery/info'));
		} catch (err) {
			fail(err);
		}
		refreshFiles('gallery');
		refreshFiles('icon');
		refreshImages('emoji');
		refreshImages('sticker');
		refreshPrints();
		refreshInventory();
	});

	function fileForm(blob: Blob, tag: string, extra: Record<string, string | number> = {}): FormData {
		const form = new FormData();
		form.append('file', blob, 'blob');
		form.append('tag', tag);
		for (const [key, value] of Object.entries(extra)) form.append(key, String(value));
		return form;
	}

	async function uploadFile(tab: FileTab, blob: Blob, square: boolean, tag: string, extra: Record<string, string | number> = {}) {
		const created = await api.upload<UserFile>(path('/gallery/files'), fileForm(await fitImage(blob, square), tag, extra));
		files[tab] = [created, ...files[tab]];
	}

	const uploadGallery = (blob: Blob) => uploadFile('gallery', blob, false, 'gallery');
	const uploadIcon = (blob: Blob) => uploadFile('icon', blob, true, 'icon');

	/** The upload dialog's upload: an emoji or sticker then reloads its list, as the original does. */
	async function uploadFromDialog(blob: Blob, emoji: EmojiOptions): Promise<boolean> {
		const kind = uploadKind;
		try {
			await runUpload(async () => {
				if (kind === 'print') {
					const form = new FormData();
					form.append('image', await fitPrint(blob, printCropBorder), 'image');
					form.append('note', printNote);
					form.append('timestamp', printTimestamp(new Date()));
					const created = await api.upload<Print>(path('/gallery/prints'), form);
					prints = [created, ...prints];
					return;
				}
				const fields = kind === 'emoji' ? emojiUploadFields(emoji) : { tag: 'sticker', maskTag: 'square' };
				const { tag, ...extra } = fields;
				await api.upload<UserFile>(path('/gallery/files'), fileForm(await fitImage(blob, true), String(tag), extra));
				void refreshImages(kind);
			});
			return true;
		} catch {
			// runUpload has said why.
			return false;
		}
	}

	function openUpload(kind: UploadKind, file: File | null = null) {
		uploadKind = kind;
		uploadPicked = file;
		uploadOpen = true;
	}

	function openSlots(kind: ImageKind) {
		slotsKind = kind;
		slotsOpen = true;
	}

	/** A picture dropped on the emoji, sticker or print tab opens the upload dialog with it. */
	function onDropToDialog(e: DragEvent, kind: UploadKind) {
		e.preventDefault();
		const file = e.dataTransfer?.files?.[0];
		if (!file) return;
		if (!isImageType(file.type)) {
			message = m.message_file_not_image();
			return;
		}
		openUpload(kind, file);
	}

	async function runUpload(upload: () => Promise<void>) {
		pendingUploads += 1;
		message = '';
		try {
			await Promise.race([upload(), new Promise((_, reject) => setTimeout(() => reject(new Error('Upload timed out')), 30_000))]);
			message = 'Upload completed';
		} catch (err) {
			message = `Upload failed: ${err instanceof Error ? err.message : String(err)}`;
			throw err;
		} finally {
			pendingUploads -= 1;
		}
	}

	function onFileChosen(e: Event, aspect: number, upload: (blob: Blob) => Promise<void>) {
		const input = e.currentTarget as HTMLInputElement;
		const file = input.files?.[0];
		input.value = '';
		if (!file) return;
		const problem = imageFileProblem(file);
		if (problem) {
			message = problem;
			return;
		}
		cropFile = file;
		cropAspect = aspect;
		cropUpload = upload;
		cropOpen = true;
	}

	/** Dropped files skip the crop dialog, as in the original. */
	async function onDrop(e: DragEvent, upload: (file: File) => Promise<void>) {
		e.preventDefault();
		for (const file of e.dataTransfer?.files ?? []) {
			if (!isImageType(file.type)) {
				message = m.message_file_not_image();
				continue;
			}
			await runUpload(() => upload(file)).catch(() => {});
		}
	}

	async function deleteFile(tab: FileTab, id: string) {
		try {
			await api.delete(path(`/gallery/files/${encodeURIComponent(id)}`));
			files[tab] = files[tab].filter((f) => f.id !== id);
		} catch (err) {
			fail(err);
		}
	}

	/** deleteInventoryImage: an emoji or sticker is deleted by the file its image lives in, not its inventory id. */
	async function deleteImage(kind: ImageKind, fileId: string) {
		try {
			await api.delete(path(`/gallery/files/${encodeURIComponent(fileId)}`));
			images[kind] = images[kind].filter((image) => image.fileId !== fileId);
		} catch (err) {
			fail(err);
		}
	}

	async function setUserIcon(id: string) {
		if (!info) return;
		if (!info.isSupporter) {
			message = 'VRCPlus required';
			return;
		}
		if (id ? fileId(info.userIcon) === id : !info.userIcon) return;
		try {
			const result = await api.put<{ userIcon: string }>(path('/gallery/icon'), { fileId: id });
			info = { ...info, userIcon: result.userIcon };
			message = 'Profile icon changed';
		} catch (err) {
			fail(err);
		}
	}

	async function deletePrint(id: string) {
		if (favoritePrints.includes(id)) {
			message = 'This print is in your favorites. Please remove it from your favorites before deleting it.';
			return;
		}
		try {
			await api.delete(path(`/gallery/prints/${encodeURIComponent(id)}`));
			prints = prints.filter((p) => p.id !== id);
		} catch (err) {
			fail(err);
		}
	}

	async function toggleFavoritePrint(id: string) {
		const favoritePath = path(`/gallery/prints/${encodeURIComponent(id)}/favorite`);
		try {
			if (favoritePrints.includes(id)) {
				await api.delete(favoritePath);
				favoritePrints = favoritePrints.filter((p) => p !== id);
			} else {
				await api.put(favoritePath);
				favoritePrints = [...favoritePrints, id];
			}
		} catch (err) {
			fail(err);
		}
	}

	async function consumeBundle(id: string) {
		try {
			await api.post(path(`/inventory/${encodeURIComponent(id)}/consume`));
			await refreshInventory();
		} catch (err) {
			fail(err);
		}
	}

	async function redeem() {
		const code = redeemCode.trim();
		if (!code) return;
		try {
			await api.post(path('/inventory/redeem'), { code });
			message = 'Code redeemed successfully';
			redeemOpen = false;
			redeemCode = '';
			await refreshInventory();
		} catch (err) {
			fail(err);
		}
	}

	function emojiFileName(emoji: InventoryImage): string {
		if (emoji.frames) return `${emoji.name}_${emoji.animationStyle}animationStyle_${emoji.frames}frames_${emoji.framesOverTime}fps_${emoji.loopStyle || 'linear'}loopStyle.png`;
		return `${emoji.name}_${emoji.animationStyle}animationStyle.png`;
	}

	function printFileName(print: Print): string {
		const local = print.createdAt ? localAsUtc(new Date(print.createdAt)) : print.timestamp ? new Date(print.timestamp) : localAsUtc();
		const date = local.toISOString().replace(/:/g, '-').replace(/T/g, '_').replace(/Z/g, '');
		return `${print.authorName}_${date}_${print.id}.png`;
	}
</script>

<svelte:head><title>Inventory · VRCXD</title></svelte:head>

{#snippet refreshUpload(refresh: () => void, inputId: string)}
	<div class="flex">
		<Button variant="outline" size="sm" class="rounded-r-none" onclick={refresh}><RefreshCw class="size-4" />{m.dialog_note_export_refresh()}</Button>
		<Button variant="outline" size="sm" class="-ml-px rounded-l-none" disabled={!canUpload} onclick={() => document.getElementById(inputId)?.click()}><Upload class="size-4" />{m.dialog_gallery_icons_upload()}</Button>
	</div>
{/snippet}

{#snippet tabLabel(label: string, count: number, limit?: number)}
	<span>{label}<span class="ml-[5px] text-xs">{count}{limit === undefined ? '' : `/${limit}`}</span></span>
{/snippet}

{#snippet imageToolbar(kind: ImageKind, showVrc: { value: boolean }, slotsLabel: string, showLabel: string)}
	<div class="flex flex-wrap items-center gap-2">
		<div class="flex">
			<Button variant="outline" size="sm" class="rounded-r-none" disabled={imagesLoading[kind]} onclick={() => refreshImages(kind)}><RefreshCw class={['size-4', imagesLoading[kind] && 'animate-spin']} />{m.dialog_gallery_icons_refresh()}</Button>
			<Button variant="outline" size="sm" class="-ml-px rounded-none" disabled={!canUpload} onclick={() => openUpload(kind)}><Upload class="size-4" />{m.dialog_gallery_icons_upload()}</Button>
			<Button variant="outline" size="sm" class="-ml-px rounded-l-none" onclick={() => openSlots(kind)}><LayoutGrid class="size-4" />{slotsLabel}</Button>
		</div>
		<label class="inline-flex items-center gap-2 text-sm"><input type="checkbox" class="accent-primary" bind:checked={showVrc.value} />{showLabel}</label>
	</div>
{/snippet}

{#snippet deleteButton(onclick: () => void)}
	<Button size="icon-sm" variant="ghost" class="rounded-full text-destructive" aria-label={m.dialog_world_actions_delete()} {onclick}><Trash2 class="size-4" /></Button>
{/snippet}

<div class="h-full overflow-y-auto p-4">
	<div class="ml-2 flex items-center gap-2">
		<Button variant="ghost" size="sm" class="mr-3" href="/tools"><ArrowLeft class="size-4" />{m.view_tools_header()}</Button>
		<span class="text-lg font-semibold">{m.view_tools_pictures_gallery()}</span>
	</div>
	{#if message}<p class="mt-2 ml-2 text-xs text-muted-foreground">{message}</p>{/if}

	<Tabs.Root bind:value={activeTab} class="mt-3">
		<Tabs.List>
			<Tabs.Trigger value="gallery">{@render tabLabel('Photos', files.gallery.length, info?.limits.gallery)}</Tabs.Trigger>
			<Tabs.Trigger value="icons">{@render tabLabel('Icons', files.icon.length, info?.limits.icons)}</Tabs.Trigger>
			<Tabs.Trigger value="emojis">{@render tabLabel('Emojis', ugcCount(images.emoji), info?.limits.emoji)}</Tabs.Trigger>
			<Tabs.Trigger value="stickers">{@render tabLabel('Stickers', ugcCount(images.sticker), info?.limits.stickers)}</Tabs.Trigger>
			<Tabs.Trigger value="prints">{@render tabLabel('Prints', prints.length, info?.limits.prints)}</Tabs.Trigger>
			<Tabs.Trigger value="inventory">{@render tabLabel('Inventory', inventory.length)}</Tabs.Trigger>
		</Tabs.List>

		<Tabs.Content value="gallery">
			<div role="presentation" ondragover={(e) => e.preventDefault()} ondrop={(e) => onDrop(e, uploadGallery)}>
				<input id="GalleryUploadButton" type="file" accept="image/*" class="hidden" onchange={(e) => onFileChosen(e, 4 / 3, uploadGallery)} />
				{@render refreshUpload(() => refreshFiles('gallery'), 'GalleryUploadButton')}
				<div class="mt-3 grid gap-3" style="grid-template-columns: repeat(auto-fill, minmax(180px, 1fr))">
					{#each files.gallery.filter((f) => f.url) as image (image.id)}
						<div class="overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm">
							<ViewableImage src={image.url} imageClass="aspect-[4/3] w-full rounded-t-md object-cover" />
							<div class="flex gap-1 p-2">{@render deleteButton(() => deleteFile('gallery', image.id))}</div>
						</div>
					{/each}
				</div>
			</div>
		</Tabs.Content>

		<Tabs.Content value="icons">
			<div role="presentation" ondragover={(e) => e.preventDefault()} ondrop={(e) => onDrop(e, uploadIcon)}>
				<input id="VRCPlusIconUploadButton" type="file" accept="image/*" class="hidden" onchange={(e) => onFileChosen(e, 1, uploadIcon)} />
				<div class="flex items-center gap-2">
					{@render refreshUpload(() => refreshFiles('icon'), 'VRCPlusIconUploadButton')}
					<Button variant="outline" size="sm" disabled={!info?.userIcon || info.userIcon === info.currentAvatarImageUrl} onclick={() => setUserIcon('')}><X class="size-4" />{m.view_favorite_clear()}</Button>
				</div>
				<div class="mt-3 grid gap-3" style="grid-template-columns: repeat(auto-fill, minmax(160px, 1fr))">
					{#each files.icon.filter((f) => f.url) as image (image.id)}
						{@const current = fileId(info?.userIcon) === image.id}
						<div class="overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm {current ? 'ring-2 ring-primary' : ''}">
							<ViewableImage src={image.url} imageClass="aspect-square w-full rounded-t-md object-cover" />
							<div class="flex gap-1 p-2">
								{@render deleteButton(() => deleteFile('icon', image.id))}
								<Button size="icon-sm" class="rounded-full" variant={current ? 'default' : 'ghost'} aria-label="Use as icon" onclick={() => setUserIcon(image.id)}><Check class="size-4" /></Button>
							</div>
						</div>
					{/each}
				</div>
			</div>
		</Tabs.Content>

		<Tabs.Content value="emojis">
			<div role="presentation" ondragover={(e) => e.preventDefault()} ondrop={(e) => onDropToDialog(e, 'emoji')}>
				{@render imageToolbar('emoji', inventorySettings.showVrcEmojis, m.dialog_gallery_icons_emoji_slots_header(), m.dialog_gallery_icons_show_vrc_emojis())}
				<div class={['mt-3 grid gap-3 transition-opacity', imagesLoading.emoji && 'pointer-events-none opacity-50']} style="grid-template-columns: repeat(auto-fill, minmax(160px, 1fr))">
					{#each shownEmojis as image (image.id)}
						<div class="overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm">
							<ViewableImage src={image.imageUrl} fileName={emojiFileName(image)}><EmojiImage url={imageSrc(image.imageUrl) ?? image.imageUrl} frames={image.frames} fps={image.framesOverTime} loopStyle={image.loopStyle} /></ViewableImage>
							<div class="flex flex-wrap items-center gap-1 px-2.5 pt-1.5 text-xs text-muted-foreground">
								{#if image.loopStyle === 'pingpong'}<span title={m.dialog_gallery_icons_emoji_loop_pingpong()}><RefreshCw class="size-3" /></span>{/if}
								<span>{image.animationStyle}</span>
								{#if image.framesOverTime}<span>{image.framesOverTime}fps</span>{/if}
								{#if image.frames}<span>{image.frames}frames</span>{/if}
							</div>
							{#if canDeleteImage(image)}<div class="flex gap-1 p-2">{@render deleteButton(() => deleteImage('emoji', image.fileId!))}</div>{:else}<div class="h-2"></div>{/if}
						</div>
					{/each}
				</div>
			</div>
		</Tabs.Content>

		<Tabs.Content value="stickers">
			<div role="presentation" ondragover={(e) => e.preventDefault()} ondrop={(e) => onDropToDialog(e, 'sticker')}>
				{@render imageToolbar('sticker', inventorySettings.showVrcStickers, m.dialog_gallery_icons_sticker_slots_header(), m.dialog_gallery_icons_show_vrc_stickers())}
				<div class={['mt-3 grid gap-3 transition-opacity', imagesLoading.sticker && 'pointer-events-none opacity-50']} style="grid-template-columns: repeat(auto-fill, minmax(160px, 1fr))">
					{#each shownStickers as image (image.id)}
						<div class="overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm">
							{#if image.frames}
								<ViewableImage src={image.imageUrl}><EmojiImage url={imageSrc(image.imageUrl) ?? image.imageUrl} frames={image.frames} fps={image.framesOverTime} loopStyle={image.loopStyle} /></ViewableImage>
							{:else}
								<ViewableImage src={image.imageUrl} imageClass="aspect-square w-full rounded-t-md object-cover" />
							{/if}
							{#if canDeleteImage(image)}<div class="flex gap-1 p-2">{@render deleteButton(() => deleteImage('sticker', image.fileId!))}</div>{:else}<div class="h-2"></div>{/if}
						</div>
					{/each}
				</div>
			</div>
		</Tabs.Content>

		<Tabs.Content value="prints">
			<div role="presentation" ondragover={(e) => e.preventDefault()} ondrop={(e) => onDropToDialog(e, 'print')}>
				<div class="flex">
					<Button variant="outline" size="sm" class="rounded-r-none" onclick={refreshPrints}><RefreshCw class="size-4" />{m.dialog_gallery_icons_refresh()}</Button>
					<Button variant="outline" size="sm" class="-ml-px rounded-l-none" disabled={!canUpload} onclick={() => openUpload('print')}><Upload class="size-4" />{m.dialog_gallery_icons_upload()}</Button>
				</div>
				<div class="mt-3 grid gap-3" style="grid-template-columns: repeat(auto-fill, minmax(200px, 1fr))">
					{#each prints as print (print.id)}
						{@const favorite = favoritePrints.includes(print.id)}
						<div class="overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm">
							<ViewableImage src={print.files?.image} fileName={printFileName(print)} imageClass="aspect-[16/9] w-full rounded-t-md object-cover" />
							<div class="min-w-0 px-2.5 pt-1.5 text-xs text-muted-foreground">
								{#if print.note}<div class="truncate text-sm font-medium text-foreground">{print.note}</div>{/if}
								<div class="truncate">{#if print.worldId}<a class="hover:underline" href={worldHref(print.worldId)}>{print.worldName ?? print.worldId}</a>{:else}{print.worldName ?? ' '}{/if}</div>
								<div class="truncate font-mono">
									{#if print.authorId}<a class="hover:underline" href={userHref(print.authorId)}>{print.authorName ?? print.authorId}</a>{:else}&nbsp;{/if}
								</div>
								{#if print.createdAt}<div class="truncate font-mono text-2xs">{formatDateFilter(print.createdAt, 'long')}</div>{/if}
							</div>
							<div class="flex gap-1 p-2">
								{@render deleteButton(() => deletePrint(print.id))}
								<Button size="icon-sm" variant="ghost" class="ml-auto rounded-full" aria-label={favorite ? 'Remove from favorites' : 'Add to favorites'} onclick={() => toggleFavoritePrint(print.id)}>
									<Star class="size-4 {favorite ? 'fill-yellow-500 text-yellow-500' : 'hover:text-yellow-500'}" />
								</Button>
							</div>
						</div>
					{/each}
				</div>
			</div>
		</Tabs.Content>

		<Tabs.Content value="inventory">
			<div class="flex flex-wrap items-center gap-2">
				<div class="flex">
					<Button variant="outline" size="sm" class="rounded-r-none" disabled={inventoryLoading} onclick={refreshInventory}><RefreshCw class={['size-4', inventoryLoading && 'animate-spin']} />{m.dialog_note_export_refresh()}</Button>
					<Button variant="outline" size="sm" class="-ml-px rounded-l-none" onclick={() => (redeemOpen = true)}><Gift class="size-4" />{m.dialog_gallery_icons_redeem()}</Button>
				</div>
				<Select.Root type="single" bind:value={inventoryFilter}>
					<Select.Trigger size="sm" class="w-44">{inventoryFilterLabel}</Select.Trigger>
					<Select.Content>
						<Select.Item value="all">{m.dialog_gallery_icons_all_types()}</Select.Item>
						{#each inventoryTypes as type (type.value)}
							<Select.Item value={type.value}>{type.label}</Select.Item>
						{/each}
					</Select.Content>
				</Select.Root>
				<label class="inline-flex items-center gap-2 text-sm"><input type="checkbox" class="accent-primary" bind:checked={inventoryArchived} />{m.dialog_gallery_icons_show_archived()}</label>
			</div>
			<div class={['mt-3 grid gap-3 transition-opacity', inventoryLoading && 'pointer-events-none opacity-50']} style="grid-template-columns: repeat(auto-fill, minmax(180px, 1fr))">
				{#each inventory as item (item.id)}
					{@const preview = previewCosmetics(item, (id) => cosmetics.template(id))}
					<div class="relative overflow-hidden rounded-md border hover:bg-accent hover:shadow-sm" role="listitem" data-testid="inventory-item" onmouseenter={() => markSeen(item)}>
						{#if isNewItem(item)}<Badge class="absolute top-2 right-2 z-1">{m.dialog_gallery_icons_new_item()}</Badge>{/if}
						<HoverCard.Root openDelay={300} closeDelay={0}>
							<HoverCard.Trigger>
								{#snippet child({ props })}
									<div {...props}><ViewableImage src={item.imageUrl} imageClass="aspect-square w-full rounded-t-md object-cover" /></div>
								{/snippet}
							</HoverCard.Trigger>
							{#if preview.length}
								<HoverCard.Content side="right" class="w-auto overflow-hidden rounded-[15px] p-0"><CosmeticPreviewCard items={preview} /></HoverCard.Content>
							{/if}
						</HoverCard.Root>
						<div class="min-w-0 px-2.5 pt-1.5 text-xs text-muted-foreground">
							<div class="truncate text-sm font-medium text-foreground">{item.name}</div>
							{#if item.description}<div class="truncate">{item.description}</div>{/if}
							<div class="truncate font-mono text-2xs">{formatDateFilter(item.created_at, 'long')}</div>
							<div>{item.itemTypeLabel || item.itemType}</div>
						</div>
						<div class="flex items-center gap-1 p-2">
							{#if item.itemType === 'bundle'}<Button size="sm" onclick={() => consumeBundle(item.id)}>{m.dialog_gallery_icons_consume_bundle()}</Button>{/if}
							{#if item.isArchived}
								<Button size="icon-sm" variant="ghost" class="ml-auto rounded-full" title={m.dialog_gallery_icons_unarchive()} aria-label={m.dialog_gallery_icons_unarchive()} onclick={() => setArchived(item, false)}><ArchiveRestore class="size-4" /></Button>
							{:else if !item.isGlobal}
								<Button size="icon-sm" variant="ghost" class="ml-auto rounded-full text-destructive" title={m.dialog_gallery_icons_archive()} aria-label={m.dialog_gallery_icons_archive()} onclick={() => setArchived(item, true)}><Trash2 class="size-4" /></Button>
							{/if}
						</div>
					</div>
				{/each}
			</div>
		</Tabs.Content>
	</Tabs.Root>
</div>

<GalleryUploadDialog bind:open={uploadOpen} kind={uploadKind} bind:file={uploadPicked} bind:note={printNote} bind:cropBorder={printCropBorder} onupload={uploadFromDialog} />
<ItemSlotsDialog bind:open={slotsOpen} kind={slotsKind} items={images[slotsKind]} onrefresh={() => refreshImages(slotsKind)} />

<ImageCropDialog bind:open={cropOpen} title={m.dialog_gallery_icons_upload()} aspectRatio={cropAspect} file={cropFile} onconfirm={(blob) => runUpload(() => cropUpload(blob))} />

<Dialog.Root bind:open={redeemOpen}>
	<Dialog.Content class="sm:max-w-md">
		<Dialog.Header><Dialog.Title>{m.prompt_redeem_header()}</Dialog.Title></Dialog.Header>
		<Input placeholder={m.prompt_redeem_description()} bind:value={redeemCode} />
		<Dialog.Footer>
			<Button variant="secondary" size="sm" onclick={() => (redeemOpen = false)}>{m.view_login_qr_cancel()}</Button>
			<Button size="sm" disabled={!redeemCode.trim()} onclick={redeem}>{m.dialog_gallery_icons_redeem()}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>

