<script lang="ts">
	import { untrack } from 'svelte';
	import { m } from '#lib/paraglide/messages.js';
	import Crop from '@lucide/svelte/icons/crop';
	import ImagePlus from '@lucide/svelte/icons/image-plus';
	import Upload from '@lucide/svelte/icons/upload';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import EmojiImage from '#lib/components/tools/emoji-image.svelte';
	import ImageCropDialog from '#lib/components/tools/image-crop-dialog.svelte';
	import { imageSrc } from '#lib/api/links.js';
	import { EMOJI_STYLE_URL, EMOJI_STYLES, imageFileProblem } from '#lib/content/image-upload.js';
	import { DEFAULT_EMOJI_OPTIONS, emojiOptionsFromFileName, uploadAspectRatio, uploadSource, type EmojiOptions, type UploadKind } from '#lib/content/gallery-upload.js';

	// The original's GalleryImageUploadDialog (upstream 71e5dce7): pick or drop a picture, see it,
	// crop it if wanted (not an animated sheet), set the emoji's animation or the print's note and
	// border, then upload. The page does the upload itself and says how it went.
	let {
		open = $bindable(false),
		kind,
		file = $bindable(null),
		note = $bindable(''),
		cropBorder = $bindable(true),
		onupload
	}: {
		open?: boolean;
		kind: UploadKind;
		/** The picture to start with, such as one dropped on the page. */
		file?: File | null;
		note?: string;
		cropBorder?: boolean;
		/** Uploads and reports how it went; true when it worked. */
		onupload: (blob: Blob, emoji: EmojiOptions) => Promise<boolean>;
	} = $props();

	const PREVIEW_SIZE = 192;

	let input = $state<HTMLInputElement | null>(null);
	let options = $state<EmojiOptions>({ ...DEFAULT_EMOJI_OPTIONS });
	let cropped = $state<Blob | null>(null);
	let previewUrl = $state('');
	let croppedUrl = $state('');
	let dragOver = $state(false);
	let uploading = $state(false);
	let cropOpen = $state(false);
	let problem = $state('');

	const isEmoji = $derived(kind === 'emoji');
	const animated = $derived(isEmoji && options.animated);
	const aspectRatio = $derived(uploadAspectRatio(kind));
	const previewWidth = $derived(Math.round(PREVIEW_SIZE * aspectRatio));
	const header = $derived(kind === 'emoji' ? m.dialog_gallery_icons_emoji_upload_header() : kind === 'sticker' ? m.dialog_gallery_icons_sticker_upload_header() : m.dialog_gallery_icons_print_upload_header());

	// The animation style resets with the kind, as the original's watch on it.
	$effect(() => {
		void kind;
		untrack(() => (options = { ...options, animated: false }));
	});

	// Previews follow the picture and its crop; both go when the dialog closes.
	$effect(() => {
		if (!file) return;
		const url = URL.createObjectURL(file);
		previewUrl = url;
		return () => {
			URL.revokeObjectURL(url);
			previewUrl = '';
		};
	});

	$effect(() => {
		if (!cropped) return;
		const url = URL.createObjectURL(cropped);
		croppedUrl = url;
		return () => {
			URL.revokeObjectURL(url);
			croppedUrl = '';
		};
	});

	$effect(() => {
		if (open) return;
		file = null;
		cropped = null;
		problem = '';
	});

	function choose(next: File | undefined) {
		dragOver = false;
		if (!next) return;
		const reason = imageFileProblem(next);
		if (reason) {
			problem = reason;
			return;
		}
		problem = '';
		cropped = null;
		file = next;
	}

	// A dropped or opened-with picture of an emoji sets its options from its name too.
	let named: File | null = null;
	$effect(() => {
		if (!file || file === named) return;
		named = file;
		const name = file.name;
		if (isEmoji) untrack(() => (options = emojiOptionsFromFileName(name, options)));
	});

	async function upload() {
		if (!file) return;
		uploading = true;
		try {
			// On a failure the page says why and the dialog stays open to try again.
			if (await onupload(uploadSource<Blob>(animated, file, cropped), options)) open = false;
		} finally {
			uploading = false;
		}
	}
</script>

<Dialog.Root bind:open>
	<Dialog.Content class="sm:max-w-xl" onOpenAutoFocus={(e) => e.preventDefault()}>
		<Dialog.Header><Dialog.Title>{header}</Dialog.Title></Dialog.Header>

		<input
			bind:this={input}
			type="file"
			accept="image/*"
			class="hidden"
			data-testid="gallery-upload-input"
			onchange={(e) => {
				const target = e.currentTarget;
				choose(target.files?.[0]);
				target.value = '';
			}}
		/>

		<div class="flex flex-col gap-4">
			<button
				type="button"
				class={[
					'relative mx-auto flex cursor-pointer flex-col items-center justify-center gap-2 overflow-hidden rounded-lg border-2 border-dashed p-2 text-center text-sm text-muted-foreground hover:bg-accent',
					dragOver && 'border-primary bg-accent',
					previewUrl && 'border-solid p-0'
				]}
				style:width="{previewWidth}px"
				style:height="{PREVIEW_SIZE}px"
				onclick={() => input?.click()}
				ondragover={(e) => {
					e.preventDefault();
					dragOver = true;
				}}
				ondragleave={() => (dragOver = false)}
				ondrop={(e) => {
					e.preventDefault();
					choose(e.dataTransfer?.files?.[0]);
				}}
			>
				{#if previewUrl && animated}
					{#key `${options.fps}:${options.frames}:${options.pingPong}`}
						<EmojiImage url={previewUrl} frames={options.frames || 2} fps={options.fps || 1} loopStyle={options.pingPong ? 'pingpong' : 'linear'} size={PREVIEW_SIZE - 4} class="" />
					{/key}
				{:else if previewUrl}
					<img src={croppedUrl || previewUrl} alt="" class="absolute inset-0 size-full object-cover" />
				{:else}
					<ImagePlus class="size-6" />
					<span>{m.dialog_gallery_icons_upload_drop_hint()}</span>
				{/if}
			</button>
			{#if problem}<p class="text-center text-xs text-destructive">{problem}</p>{/if}

			{#if kind === 'print'}
				<Input maxlength={32} placeholder={m.dialog_gallery_icons_note()} bind:value={note} />
				<label class="inline-flex items-center gap-2 text-sm"><input type="checkbox" class="accent-primary" bind:checked={cropBorder} />{m.dialog_gallery_icons_crop_print_border()}</label>
			{/if}

			{#if isEmoji}
				<div class="flex flex-col gap-1.5">
					<span class="text-sm font-medium">{m.dialog_gallery_icons_emoji_animation_styles()}</span>
					<Select.Root type="single" bind:value={options.animationStyle}>
						<Select.Trigger size="sm" class="w-full" aria-label={m.dialog_gallery_icons_emoji_animation_styles()}>{options.animationStyle}</Select.Trigger>
						<Select.Content class="max-h-80">
							{#each Object.entries(EMOJI_STYLES) as [name, fileName] (name)}
								<Select.Item value={name}>
									<span class="flex items-center gap-2"><img src={imageSrc(EMOJI_STYLE_URL + fileName)} alt="" loading="lazy" class="size-10 rounded-sm object-cover" />{name}</span>
								</Select.Item>
							{/each}
						</Select.Content>
					</Select.Root>
				</div>
				<label class="inline-flex items-center gap-2 text-sm"><input type="checkbox" class="accent-primary" bind:checked={options.animated} />{m.dialog_gallery_icons_emoji_animation_type()}</label>
			{/if}

			{#if animated}
				<div class="flex flex-col gap-3 rounded-lg border p-3">
					<span class="text-sm text-muted-foreground">{m.dialog_gallery_icons_flipbook_info()}</span>
					<div class="grid grid-cols-2 gap-3">
						<label class="flex flex-col gap-1.5 text-sm">{m.dialog_gallery_icons_emoji_animation_fps()}<Input type="number" min="1" max="64" step="1" bind:value={options.fps} /></label>
						<label class="flex flex-col gap-1.5 text-sm">{m.dialog_gallery_icons_emoji_animation_frame_count()}<Input type="number" min="2" max="64" step="1" bind:value={options.frames} /></label>
					</div>
					<Tooltip.Provider>
						<Tooltip.Root>
							<Tooltip.Trigger class="self-start">
								{#snippet child({ props })}
									<label {...props} class="inline-flex items-center gap-2 self-start text-sm"><input type="checkbox" class="accent-primary" bind:checked={options.pingPong} />{m.dialog_gallery_icons_emoji_loop_pingpong()}</label>
								{/snippet}
							</Tooltip.Trigger>
							<Tooltip.Content side="top">{m.dialog_gallery_icons_emoji_loop_pingpong_tooltip()}</Tooltip.Content>
						</Tooltip.Root>
					</Tooltip.Provider>
					<Button size="sm" variant="outline" class="self-start" href="https://vrcemoji.com" target="_blank" rel="noopener noreferrer">{m.dialog_gallery_icons_create_animated_emoji()}</Button>
				</div>
			{/if}
		</div>

		<Dialog.Footer>
			<Button variant="secondary" size="sm" onclick={() => (open = false)}>{m.common_actions_cancel()}</Button>
			{#if !animated}
				<Button variant="outline" size="sm" disabled={!file || uploading} onclick={() => (cropOpen = true)}><Crop class="size-4" />{m.dialog_gallery_icons_upload_crop()}</Button>
			{/if}
			<Button size="sm" disabled={!file || uploading} onclick={upload}><Upload class="size-4" />{m.dialog_gallery_icons_upload()}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>

<ImageCropDialog
	bind:open={cropOpen}
	title={m.dialog_gallery_icons_upload_crop()}
	confirmLabel={m.dialog_gallery_icons_upload_crop()}
	{aspectRatio}
	{file}
	onconfirm={async (blob) => {
		// The crop dialog hands back the picture itself when nothing was cropped.
		cropped = blob === file ? null : blob;
	}}
/>
