<script lang="ts">
	import LinkIcon from '@lucide/svelte/icons/link';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { getFaviconUrl } from '#lib/helpers/format.js';
	import { externalLinkClick } from '#lib/nav/external-link.svelte.js';

	// A bio or group link as the original draws it: the site's favicon, opening through the
	// external link prompt. The link shows on hover as the browser's title, or with `tooltip` as a
	// tooltip (inside a Tooltip.Provider). With `fallback`, a link icon stands in when there is no
	// favicon or it does not load, as the original's user dialog does (upstream PR 1031).
	let { link, tooltip = false, fallback = false, class: className = '' }: { link: string; tooltip?: boolean; fallback?: boolean; class?: string } = $props();

	let broken = $state(false);
	const favicon = $derived(getFaviconUrl(link));
</script>

{#snippet anchor(props: Record<string, unknown> = {})}
	<a {...props} href={link} target="_blank" rel="noopener noreferrer" title={tooltip ? undefined : link} onclick={externalLinkClick(link)}>
		{#if !fallback || (favicon && !broken)}
			<img src={favicon} alt="" class={['size-4 cursor-pointer align-middle', className]} loading="lazy" onerror={fallback ? () => (broken = true) : undefined} />
		{:else}
			<LinkIcon class="size-4" />
		{/if}
	</a>
{/snippet}

{#if tooltip}
	<Tooltip.Root>
		<Tooltip.Trigger>
			{#snippet child({ props })}{@render anchor(props)}{/snippet}
		</Tooltip.Trigger>
		<Tooltip.Content>{link}</Tooltip.Content>
	</Tooltip.Root>
{:else}
	{@render anchor()}
{/if}
