<script lang="ts">
	import type { Snippet } from 'svelte';
	import { cn } from '#lib/utils.js';

	// The original's InstanceUserList (upstream c81158dc): the people in an instance under its row,
	// indented to sit under the instance's name, in columns that fill the width. Its rows are
	// PersonRow with `fill`, and the creator among them wears the crown (`creator`).
	let { class: className = '', children }: { class?: string; children: Snippet } = $props();
</script>

<div class={cn('grid grid-cols-[repeat(auto-fill,minmax(140px,1fr))] pl-5.5', className)}>
	{@render children()}
</div>
