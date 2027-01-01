import { describe, expect, it } from 'vitest';
import { emojiKeyframes, emojiSpriteStyle, framesPerLine } from '#lib/content/emoji-sprite.js';

// The original's generateEmojiStyle tests (src/shared/utils/__tests__/gallery.test.js) as upstream
// 6464a925 changed them for the percentage sizing of 71e5dce7.
describe('the animated emoji sheet', () => {
	it('uses 2, 4 or 8 frames a row by frame count', () => {
		expect(emojiSpriteStyle('u', 10, 4, 'linear', 100)).toContain('200% 200%');
		expect(emojiSpriteStyle('u', 10, 8, 'linear', 100)).toContain('400% 400%');
		expect(emojiSpriteStyle('u', 10, 20, 'linear', 100)).toContain('800% 800%');
		expect([2, 4, 5, 16, 17, 64].map(framesPerLine)).toEqual([2, 2, 4, 4, 8, 8]);
	});

	it('sizes the box itself instead of scaling a 1024 pixel sheet', () => {
		const style = emojiSpriteStyle('https://img/e.png', 10, 4, 'linear', 40);
		expect(style).toContain('width:40px;height:40px');
		expect(style).not.toContain('scale');
		expect(style).toContain("url('https://img/e.png') 0 0 / 200% 200%");
		expect(emojiSpriteStyle('u', 10, 4, null)).toContain('width:100%;height:100%');
	});

	it('plays for frames over fps, back and forth only for pingpong', () => {
		expect(emojiSpriteStyle('u', 10, 4, 'pingpong')).toContain('400ms steps(1) 0s infinite alternate running animated-emoji-4');
		expect(emojiSpriteStyle('u', 20, 8, 'linear')).toContain('400ms steps(1) 0s infinite none running animated-emoji-8');
	});

	it('steps through the frames in percentages, as animated-emoji.css does', () => {
		expect(emojiKeyframes(3)).toBe('@keyframes animated-emoji-3 { 0% { background-position: 0% 0%; }33.33333333333333% { background-position: 100% 0%; }66.66666666666666% { background-position: 0% 100%; } }');
		const five = emojiKeyframes(5);
		expect(five).toContain('20% { background-position: 33.33333333333333% 0%; }');
		expect(five).toContain('80% { background-position: 0% 33.33333333333333%; }');
	});
});
