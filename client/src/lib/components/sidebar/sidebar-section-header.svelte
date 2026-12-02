<script lang="ts">
	import ChevronDown from '@lucide/svelte/icons/chevron-down';

	// A folding section header of the sidebar panels: chevron, label and count, clicked or Enter to
	// fold. The original's FriendsSidebar writes the count after a horizontal bar, its GroupsSidebar
	// after an en dash.
	let {
		label,
		count,
		expanded,
		dash = false,
		style,
		onclick
	}: { label: string; count?: number; expanded: boolean; dash?: boolean; style?: string; onclick: () => void } = $props();
</script>

<div class="flex cursor-pointer items-center pt-4 pb-1.5 text-xs" {style} role="button" tabindex="0" {onclick} onkeydown={(e) => e.key === 'Enter' && onclick()}>
	<ChevronDown class={['size-4 transition-transform duration-200 ease-in-out', !expanded && '-rotate-90']} />
	<span class="ml-1.5">{label}{#if count !== undefined}{#if dash}{' '}&ndash; {count}{:else}&nbsp;&horbar; {count}{/if}{/if}</span>
</div>
