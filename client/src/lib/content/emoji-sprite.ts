// The original's generateEmojiStyle and animated-emoji.css (src/shared/utils/gallery.js): an
// animated emoji is a square flipbook sheet in rows of 2, 4 or 8 frames, stepped through by a CSS
// animation. Since upstream 71e5dce7 the sheet is sized and moved in percentages of the box it is
// drawn in, so it fits any size without the scale transform it had before.

/** Frames on one row of the sheet: 2 up to 4 frames, 4 up to 16, 8 beyond. */
export function framesPerLine(frames: number): number {
	if (frames > 16) return 8;
	return frames > 4 ? 4 : 2;
}

/** The keyframe steps of animated-emoji-<frames>: each frame's position as a percentage of the free space. */
export function emojiKeyframes(frames: number): string {
	const perLine = framesPerLine(frames);
	const last = perLine - 1;
	let steps = '';
	for (let i = 0; i < frames; i++) {
		const x = ((i % perLine) / last) * 100;
		const y = (Math.floor(i / perLine) / last) * 100;
		steps += `${(i / frames) * 100}% { background-position: ${x}% ${y}%; }`;
	}
	return `@keyframes ${emojiAnimationName(frames)} { ${steps} }`;
}

export const emojiAnimationName = (frames: number): string => `animated-emoji-${frames}`;

/**
 * generateEmojiStyle: the inline style of the box that plays the sheet. Without a size the box
 * fills its parent.
 */
export function emojiSpriteStyle(url: string, fps: number, frames: number, loopStyle: string | null | undefined, size?: number): string {
	const sheet = framesPerLine(frames) * 100;
	const duration = (1000 / fps) * frames;
	const direction = loopStyle === 'pingpong' ? 'alternate' : 'none';
	const box = size === undefined ? 'width:100%;height:100%' : `width:${size}px;height:${size}px`;
	return `${box};background:url('${url}') 0 0 / ${sheet}% ${sheet}%;animation:${duration}ms steps(1) 0s infinite ${direction} running ${emojiAnimationName(frames)}`;
}
