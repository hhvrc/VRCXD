<script lang="ts">
	import CosmeticImages from './cosmetic-images.svelte';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { cosmetics, type Cosmetic } from '#lib/settings/cosmetics.svelte.js';

	// The original's IconFrame: drawn over a round profile picture, 15% bigger on each side. Shown when
	// the VRChat Profile Cosmetics setting is on, or when `enabled` says so (the sidebar's own switch).
	// A `cosmetic` given whole (an inventory item's hover preview) is drawn instead of looking one up,
	// as the original's metadata prop since upstream 71e5dce7.
	let { iconFrame, cosmetic, enabled, class: className = '' }: { iconFrame?: string | null; cosmetic?: Cosmetic; enabled?: boolean; class?: string } = $props();

	const shown = $derived(enabled ?? appearance.displayVRCProfileCosmetics.value);
	const frame = $derived(shown ? (cosmetic ?? cosmetics.get('iconFrame', iconFrame)) : undefined);
</script>

{#if frame}
	<CosmeticImages cosmetic={frame} class={['pointer-events-none absolute top-[-15%] left-[-15%] h-[130%] w-[130%] max-w-none', className].join(' ')} />
{/if}
