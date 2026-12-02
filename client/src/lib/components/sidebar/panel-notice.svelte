<script lang="ts">
	import type { PanelNotice } from '#lib/people/panel-notice.svelte.js';

	let { notice }: { notice: PanelNotice } = $props();
</script>

{#if notice.text}<div class="absolute right-2 bottom-2 left-2 rounded-md border bg-card px-3 py-2 text-xs shadow">{notice.text}</div>{/if}
