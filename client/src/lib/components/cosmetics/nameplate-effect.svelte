<script lang="ts">
	import CosmeticImages from './cosmetic-images.svelte';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { cosmetics, type Cosmetic } from '#lib/settings/cosmetics.svelte.js';

	// The original's NameplateEffect: a gradient strip under the profile header with the effect's
	// animation at its right end. Shown when the VRChat Profile Cosmetics setting is on, or when
	// `enabled` says so; a `cosmetic` given whole (an inventory item's hover preview) is drawn instead
	// of looking one up. Both as the original's enabled and metadata props since upstream 71e5dce7.
	let { nameplateEffect, cosmetic, enabled, class: className = '' }: { nameplateEffect?: string | null; cosmetic?: Cosmetic; enabled?: boolean; class?: string } = $props();

	const shown = $derived(enabled ?? appearance.displayVRCProfileCosmetics.value);
	const effect = $derived(shown ? (cosmetic ?? cosmetics.get('nameplateEffect', nameplateEffect)) : undefined);
	const gradient = $derived(effect?.gradientStart && effect.gradientEnd ? `linear-gradient(90deg, #${effect.gradientStart}, #${effect.gradientEnd})` : undefined);
</script>

{#if effect}
	<div class={['absolute top-[105px] right-0 h-[50px] w-full', className]}>
		<div class="absolute inset-0 rounded-b-lg" style:background-image={gradient}></div>
		<CosmeticImages cosmetic={effect} class="absolute top-0 right-0 h-full w-auto rounded-b-lg object-contain object-right" />
	</div>
{/if}
