import { describe, expect, it } from 'vitest';
import { DEFAULT_EMOJI_OPTIONS, emojiOptionsFromFileName, emojiUploadFields, uploadAspectRatio, uploadSource } from '#lib/content/gallery-upload.js';

// Upstream 71e5dce7's GalleryImageUploadDialog.
describe('the emoji, sticker and print upload dialog', () => {
	it("reads an emoji's settings back from the name the Inventory page saves it under", () => {
		expect(emojiOptionsFromFileName('Wave_batsanimationStyle_8frames_10fps_pingpongloopStyle.png', DEFAULT_EMOJI_OPTIONS)).toEqual({
			animationStyle: 'Bats',
			animated: true,
			fps: 10,
			frames: 8,
			pingPong: true
		});
		expect(emojiOptionsFromFileName('Still_aura animationStyle.png', DEFAULT_EMOJI_OPTIONS).animated).toBe(false);
		expect(emojiOptionsFromFileName('plain.png', { ...DEFAULT_EMOJI_OPTIONS, animated: true })).toEqual({ ...DEFAULT_EMOJI_OPTIONS, animated: true });
	});

	it('sends the animation fields only for an animated emoji, ping-pong included', () => {
		expect(emojiUploadFields({ ...DEFAULT_EMOJI_OPTIONS, animationStyle: 'Bats', pingPong: true })).toEqual({ tag: 'emoji', animationStyle: 'bats', maskTag: 'square' });
		expect(emojiUploadFields({ animationStyle: 'Stop', animated: true, fps: 12, frames: 16, pingPong: true })).toEqual({
			tag: 'emojianimated',
			animationStyle: 'stop',
			maskTag: 'square',
			frames: 16,
			framesOverTime: 12,
			loopStyle: 'pingpong'
		});
	});

	it('uploads the crop when there is one, never for an animated sheet', () => {
		expect(uploadSource(false, 'picked', 'cropped')).toBe('cropped');
		expect(uploadSource(false, 'picked', null)).toBe('picked');
		expect(uploadSource(true, 'picked', 'cropped')).toBe('picked');
	});

	it('crops prints to 16:9 and the rest square', () => {
		expect(uploadAspectRatio('print')).toBeCloseTo(16 / 9);
		expect(uploadAspectRatio('emoji')).toBe(1);
		expect(uploadAspectRatio('sticker')).toBe(1);
	});
});
