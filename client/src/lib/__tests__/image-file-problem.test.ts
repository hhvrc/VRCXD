import { describe, expect, test, vi } from 'vitest';
import { chosenImage, fitImage, imageFileProblem, isImageType, MAX_GALLERY_SELECT_BYTES, MAX_INPUT_BYTES } from '../content/image-upload.js';
import { m } from '../paraglide/messages.js';

// The original's handleImageUploadInput: 20 MB or more is too large, and the type must match /image.*/.
describe('a chosen image file', () => {
	test('an image under the limit can be uploaded', () => {
		expect(imageFileProblem({ size: MAX_INPUT_BYTES - 1, type: 'image/png' })).toBeNull();
	});

	test('the limit itself is too large', () => {
		expect(imageFileProblem({ size: MAX_INPUT_BYTES, type: 'image/png' })).toBe(m.message_file_too_large());
	});

	test('a picker can allow more, as the gallery select', () => {
		expect(imageFileProblem({ size: MAX_INPUT_BYTES, type: 'image/png' }, MAX_GALLERY_SELECT_BYTES)).toBeNull();
		expect(imageFileProblem({ size: MAX_GALLERY_SELECT_BYTES, type: 'image/png' }, MAX_GALLERY_SELECT_BYTES)).toBe(m.message_file_too_large());
	});

	test('a file that is not an image is refused', () => {
		expect(imageFileProblem({ size: 10, type: 'text/plain' })).toBe(m.message_file_not_image());
		expect(isImageType('')).toBe(false);
		expect(isImageType('image/webp')).toBe(true);
	});
});

describe('chosenImage', () => {
	const event = (file: File | undefined) => {
		const input = { files: file ? [file] : [], value: 'C:\\fakepath\\x.png' };
		return { event: { currentTarget: input } as unknown as Event, input };
	};

	test('hands over a usable image and empties the input so the same file can be chosen again', () => {
		const file = new File(['x'], 'a.png', { type: 'image/png' });
		const { event: e, input } = event(file);
		const problems: string[] = [];

		expect(chosenImage(e, (p) => problems.push(p))).toBe(file);
		expect(input.value).toBe('');
		expect(problems).toEqual([]);
	});

	test('says why a file is refused and hands nothing over', () => {
		const { event: e } = event(new File(['x'], 'a.txt', { type: 'text/plain' }));
		const problems: string[] = [];

		expect(chosenImage(e, (p) => problems.push(p))).toBeNull();
		expect(problems).toEqual([imageFileProblem({ size: 1, type: 'text/plain' })]);
	});

	test('holds a file to the limit the caller names', () => {
		const big = new File([new Uint8Array(30)], 'a.png', { type: 'image/png' });
		const problems: string[] = [];

		expect(chosenImage(event(big).event, (p) => problems.push(p), 20)).toBeNull();
		expect(problems).toHaveLength(1);
	});

	test('does nothing when no file was chosen', () => {
		const problems: string[] = [];

		expect(chosenImage(event(undefined).event, (p) => problems.push(p))).toBeNull();
		expect(problems).toEqual([]);
	});
});

// Very narrow uploads rounded one side to zero, so the canvas produced no PNG.
describe('upstream #831 #836 resize uploads before posting them', () => {
	test.each([[4000, 3000, 2000, 1500], [3000, 4000, 1500, 2000], [1, 6000, 1, 2000], [6000, 1, 2000, 1]])(
		'%i by %i preserves a nonempty image within the size limit', async (naturalWidth, naturalHeight, w, h) => {
			const sizes: number[][] = [];
			vi.stubGlobal('Image', class {
				naturalWidth = naturalWidth;
				naturalHeight = naturalHeight;
				onload = () => {};
				set src(_: string) { this.onload(); }
			});
			vi.stubGlobal('document', { createElement: () => ({
				width: 0, height: 0, getContext: () => ({ drawImage: vi.fn() }),
				toBlob(done: (blob: Blob) => void) {
					sizes.push([this.width, this.height]);
					done(new Blob([new Uint8Array(sizes.length === 1 && w > 1 && h > 1 ? 10000001 : 1)]));
				}
			}) });
			try {
				const png = await fitImage(new Blob(), false);
				expect(sizes[0]).toEqual([w, h]);
				expect(png.size).toBe(1);
				if (w > 1 && h > 1) expect(Math.max(...sizes[1])).toBe(1975);
			} finally {
				vi.unstubAllGlobals();
			}
		}
	);
});
