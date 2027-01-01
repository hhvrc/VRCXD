<script lang="ts">
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { languageClass } from '#lib/people/user-display.js';

	// A language's flag in a table cell, its name and code in a tooltip, as the original's tables.
	let { language }: { language: { key: string; value: string } } = $props();
</script>

<Tooltip.Root>
	<Tooltip.Trigger>
		{#snippet child({ props })}
			<span {...props} class="flags mr-1 inline-block {languageClass(language.key)}"></span>
		{/snippet}
	</Tooltip.Trigger>
	<Tooltip.Content side="top">{language.value} ({language.key})</Tooltip.Content>
</Tooltip.Root>
