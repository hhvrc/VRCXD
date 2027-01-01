<script lang="ts">
	import { cn } from '#lib/utils.js';
	import { ensureRemixicon, LUCIDE_FOR_REMIX } from '#lib/icons/remix-icons.js';

	// An icon by the class name the original (and a stored custom nav entry) uses, `ri-rss-line`.
	let { name, class: className = '' }: { name: string; class?: string } = $props();

	const Drawn = $derived(LUCIDE_FOR_REMIX[name]);
	$effect(() => {
		if (!Drawn && name) void ensureRemixicon();
	});
</script>

{#if Drawn}<Drawn class={cn('size-[1em] shrink-0', className)} aria-hidden="true" data-icon={name} />{:else}<i class={[name, className]} aria-hidden="true" data-icon={name}></i>{/if}
