import { describe, expect, test } from 'vitest';
import { imageFileProblem, isImageType, MAX_GALLERY_SELECT_BYTES, MAX_INPUT_BYTES } from '../content/image-upload.js';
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
