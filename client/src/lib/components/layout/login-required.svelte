<script lang="ts">
	import type { Snippet } from 'svelte';
	import * as Card from '#lib/components/ui/card/index.js';

	// What a page shows in place of its content while no VRChat account is logged in: the page's
	// own sentence, in a card.
	let { children }: { children: Snippet } = $props();
</script>

<Card.Root>
	<Card.Header>
		<Card.Description>{@render children()}</Card.Description>
	</Card.Header>
</Card.Root>
