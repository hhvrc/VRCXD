<script lang="ts">
	import { emojiAnimationName, emojiKeyframes, emojiSpriteStyle } from '#lib/content/emoji-sprite.js';

	// The original's Emoji component: a still image, or a flipbook sheet stepped through by a CSS
	// animation (generateEmojiStyle). The sheet is sized in percentages of the box, so a size in
	// pixels is only needed where the box has none of its own (the slots editor's radial slots).

	let {
		url,
		frames,
		fps,
		loopStyle,
		size,
		class: className = 'rounded-t-md'
	}: { url: string; frames?: number | null; fps?: number | null; loopStyle?: string | null; size?: number; class?: string } = $props();

	function ensureKeyframes(count: number) {
		const name = emojiAnimationName(count);
		if (document.getElementById(name)) return;
		const style = document.createElement('style');
		style.id = name;
		style.textContent = emojiKeyframes(count);
		document.head.appendChild(style);
	}

	const animation = $derived.by(() => {
		if (!frames || !fps) return '';
		ensureKeyframes(frames);
		return emojiSpriteStyle(url, fps, frames, loopStyle);
	});
</script>

<div class={['relative aspect-square overflow-hidden', size === undefined && 'w-full', className]} style:width={size === undefined ? undefined : `${size}px`} style:height={size === undefined ? undefined : `${size}px`}>
	{#if animation}
		<div class="absolute inset-0" style={animation}></div>
	{:else}
		<img src={url} alt="" loading="lazy" draggable="false" class="size-full object-cover" />
	{/if}
</div>
