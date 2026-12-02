<script lang="ts">
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';

	// A round refresh button, a spinner in its place while it loads. The label is its aria-label;
	// `hint: 'title'` also shows it on hover as the browser's title, `hint: 'tooltip'` as a tooltip
	// below it (inside a Tooltip.Provider).
	let {
		label,
		loading,
		onclick,
		variant = 'ghost',
		hint,
		class: className = ''
	}: { label: string; loading: boolean; onclick: () => void; variant?: 'ghost' | 'outline'; hint?: 'title' | 'tooltip'; class?: string } = $props();
</script>

{#snippet button(props: Record<string, unknown> = {})}
	<Button {...props} class={['rounded-full', className]} {variant} size="icon-sm" title={hint === 'title' ? label : undefined} aria-label={label} disabled={loading} {onclick}>
		{#if loading}<Spinner />{:else}<RefreshCw />{/if}
	</Button>
{/snippet}

{#if hint === 'tooltip'}
	<Tooltip.Root>
		<Tooltip.Trigger>
			{#snippet child({ props })}{@render button(props)}{/snippet}
		</Tooltip.Trigger>
		<Tooltip.Content side="bottom">{label}</Tooltip.Content>
	</Tooltip.Root>
{:else}
	{@render button()}
{/if}
