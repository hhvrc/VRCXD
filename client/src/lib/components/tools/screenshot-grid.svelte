<script lang="ts">
	import { tick } from 'svelte';
	import { SvelteMap } from 'svelte/reactivity';
	import ImageOff from '@lucide/svelte/icons/image-off';
	import { createThumbnailQueue } from '#lib/content/screenshot-metadata.js';

	// The upstream ScreenshotGrid (Tools/components/ScreenshotGrid.vue): a tile per picture, its
	// thumbnail made only once the tile comes near the screen, four at a time. The original asks the
	// desktop app for a 320px JPEG; here the browser scales the file it already holds and keeps the
	// result as an object URL, freed when the grid goes.

	type Item = { path: string; caption?: string };
	let { items, current = '', getFile, onselect }: { items: Item[]; current?: string; getFile: (path: string) => Promise<File | null>; onselect: (index: number) => void } = $props();

	const THUMBNAIL_SIZE = 320;

	const thumbnails = new SvelteMap<string, string | null>();
	let gridEl: HTMLDivElement | undefined = $state();

	async function makeThumbnail(path: string): Promise<string | null> {
		const file = await getFile(path);
		if (!file) return null;
		const bitmap = await createImageBitmap(file);
		try {
			const scale = Math.min(1, THUMBNAIL_SIZE / Math.max(bitmap.width, bitmap.height));
			const canvas = document.createElement('canvas');
			canvas.width = Math.max(1, Math.round(bitmap.width * scale));
			canvas.height = Math.max(1, Math.round(bitmap.height * scale));
			canvas.getContext('2d')?.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
			const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/jpeg', 0.8));
			return blob ? URL.createObjectURL(blob) : null;
		} finally {
			bitmap.close();
		}
	}

	const queue = createThumbnailQueue(
		makeThumbnail,
		(path, url) => thumbnails.set(path, url),
		(url) => URL.revokeObjectURL(url)
	);

	$effect(() => {
		return () => {
			queue.stop();
			for (const url of thumbnails.values()) if (url) URL.revokeObjectURL(url);
		};
	});

	function lazy(node: HTMLElement, path: string) {
		const observer = new IntersectionObserver(
			(entries) => {
				if (entries.some((entry) => entry.isIntersecting)) queue.request(path);
			},
			{ rootMargin: '200px' }
		);
		observer.observe(node);
		return { destroy: () => observer.disconnect() };
	}

	// As upstream, the picture shown in the detail view is scrolled to when the list changes.
	$effect(() => {
		void items;
		const path = current;
		void tick().then(() => {
			if (path && gridEl) gridEl.querySelector(`[data-path="${CSS.escape(path)}"]`)?.scrollIntoView({ block: 'center' });
		});
	});

	const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);
</script>

<div bind:this={gridEl} class="min-h-0 flex-1 overflow-y-auto">
	<div class="grid gap-3 p-1" style="grid-template-columns: repeat(auto-fill, minmax(180px, 1fr))">
		{#each items as item, index (item.path)}
			<button
				use:lazy={item.path}
				data-path={item.path}
				title={fileName(item.path)}
				type="button"
				class="flex min-w-0 flex-col gap-1 rounded-md text-left outline-none focus-visible:ring-2 focus-visible:ring-ring"
				onclick={() => onselect(index)}
			>
				<div class={['flex aspect-video w-full items-center justify-center overflow-hidden rounded-md bg-muted transition-opacity hover:opacity-80', item.path === current && 'ring-2 ring-primary']}>
					{#if thumbnails.get(item.path)}
						<img src={thumbnails.get(item.path)} alt={fileName(item.path)} class="size-full object-cover" draggable="false" />
					{:else if thumbnails.has(item.path)}
						<ImageOff class="size-5 text-muted-foreground" />
					{/if}
				</div>
				{#if item.caption}<span class="truncate px-0.5 text-xs text-muted-foreground">{item.caption}</span>{/if}
			</button>
		{/each}
	</div>
</div>
