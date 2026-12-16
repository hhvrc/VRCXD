import { describe, expect, it } from 'vitest';
import { DEFAULT_EMOJI_OPTIONS, emojiOptionsFromFileName, emojiUploadFields, fileForm, printForm, uploadAspectRatio, uploadSource } from '#lib/content/gallery-upload.js';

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

describe('upload forms', () => {
	it('a file form carries the picture as "file", the tag, and each extra field as text', () => {
		const form = fileForm(new Blob(['x']), 'emoji', { frames: 4, maskTag: 'square' });

		expect([...form.keys()]).toEqual(['file', 'tag', 'frames', 'maskTag']);
		expect(form.get('tag')).toBe('emoji');
		expect(form.get('frames')).toBe('4');
		expect((form.get('file') as File).name).toBe('blob');
	});

	it('a print form carries the picture as "image", its note and its time', () => {
		const form = printForm(new Blob(['x']), 'a note', '2026-12-16T10:00:00.000Z');

		expect([...form.keys()]).toEqual(['image', 'note', 'timestamp']);
		expect(form.get('note')).toBe('a note');
		expect(form.get('timestamp')).toBe('2026-12-16T10:00:00.000Z');
		expect((form.get('image') as File).name).toBe('image');
	});
});
