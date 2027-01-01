<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { toast } from 'svelte-sonner';
	import { api } from '#lib/api/client.js';
	import ImageCropDialog from '#lib/components/tools/image-crop-dialog.svelte';
	import { withTimeout } from '#lib/helpers/time.js';
	import { chosenImage, fitImage } from '#lib/content/image-upload.js';

	// The original's Change Image for avatars and worlds: pick a file, crop it to 4:3, fit it to
	// VRChat's limits, and the server runs the file and signature upload (uploadImageLegacy).
	let { path, imageUrl, title, onuploaded }: { path: string; imageUrl: string; title: string; onuploaded: () => void } = $props();

	let input = $state<HTMLInputElement | null>(null);
	let file = $state<File | null>(null);
	let open = $state(false);

	export function pick() {
		input?.click();
	}

	function chosen(e: Event) {
		const next = chosenImage(e);
		if (!next) return;
		file = next;
		open = true;
	}

	async function upload(blob: Blob) {
		try {
			// The list can start another edit while this image is being resized.
			const target = path;
			const original = imageUrl;
			const form = new FormData();
			form.append('image', await fitImage(blob, false), 'image.png');
			form.append('imageUrl', original);
			await withTimeout(api.upload(`${target}/image`, form), 30_000, 'Upload timed out');
			toast.success(m.message_upload_success());
			onuploaded();
		} catch (err) {
			console.error('Image upload process failed:', err);
			toast.error(m.message_upload_error());
		}
	}
</script>

<input bind:this={input} type="file" accept="image/*" class="hidden" onchange={chosen} />
<ImageCropDialog bind:open {title} aspectRatio={4 / 3} {file} onconfirm={upload} />
