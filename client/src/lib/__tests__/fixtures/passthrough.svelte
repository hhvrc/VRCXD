<script lang="ts">
	import type { Snippet } from 'svelte';

	// Stands in for a component that draws through a portal, which a server render leaves out.
	let { children }: { children?: Snippet } = $props();
</script>

{@render children?.()}
