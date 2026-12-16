// The original's GalleryImageUploadDialog (upstream 71e5dce7, src/views/Tools/dialogs): one dialog
// for emojis, stickers and prints, where a picked or dropped picture can be cropped first or sent
// as it is. These are its rules, kept out of the component so they can be tested.
import { EMOJI_STYLES } from '#lib/content/image-upload.js';

export type UploadKind = 'emoji' | 'sticker' | 'print';

export type EmojiOptions = { animationStyle: string; animated: boolean; fps: number; frames: number; pingPong: boolean };

export const DEFAULT_EMOJI_OPTIONS: EmojiOptions = { animationStyle: 'Stop', animated: false, fps: 15, frames: 4, pingPong: false };

/** Prints are 16:9; emojis and stickers square. */
export const uploadAspectRatio = (kind: UploadKind): number => (kind === 'print' ? 16 / 9 : 1);

/**
 * applyOptionsFromFileName: an emoji saved from the Inventory page carries its settings in its name
 * (`name_bouncinganimationStyle_8frames_10fps_pingpongloopStyle.png`), so uploading it again keeps them.
 */
export function emojiOptionsFromFileName(fileName: string, current: EmojiOptions): EmojiOptions {
	const next = { ...current };
	for (const part of fileName.replace(/\.[^/.]+$/, '').split('_')) {
		if (part.endsWith('animationStyle')) {
			const style = part.replace('animationStyle', '').toLowerCase();
			next.animationStyle = Object.keys(EMOJI_STYLES).find((name) => name.toLowerCase() === style) ?? next.animationStyle;
			next.animated = false;
		}
		if (part.endsWith('frames')) {
			next.animated = true;
			next.frames = parseInt(part.replace('frames', '')) || next.frames;
		}
		if (part.endsWith('fps')) next.fps = parseInt(part.replace('fps', '')) || next.fps;
		if (part.endsWith('loopStyle')) next.pingPong = part.replace('loopStyle', '').toLowerCase() === 'pingpong';
	}
	return next;
}

/** buildEmojiUploadParams: the fields VRChat's file/image takes with an emoji. Ping-pong only for an animated one. */
export function emojiUploadFields(options: EmojiOptions): Record<string, string | number> {
	const fields: Record<string, string | number> = {
		tag: options.animated ? 'emojianimated' : 'emoji',
		animationStyle: options.animationStyle.toLowerCase(),
		maskTag: 'square'
	};
	if (options.animated) {
		fields.frames = options.frames;
		fields.framesOverTime = options.fps;
		if (options.pingPong) fields.loopStyle = 'pingpong';
	}
	return fields;
}

/**
 * What is sent: an animated emoji's sheet as picked (cropping would break its frame grid, so the
 * original offers no crop for it), else the cropped picture when there is one.
 */
export function uploadSource<T>(animated: boolean, picked: T, cropped: T | null): T {
	return animated ? picked : (cropped ?? picked);
}

/** The time on the viewer's clock, written as if it were UTC, which is what VRChat wants for a print. */
export function localAsUtc(date = new Date()): Date {
	const shifted = new Date(date);
	shifted.setMinutes(shifted.getMinutes() - shifted.getTimezoneOffset());
	return shifted;
}

/** A print's timestamp field: the local time to the second. */
export const printTimestamp = (date: Date): string => localAsUtc(date).toISOString().slice(0, 19);

/** The form VRChat's file upload takes: the picture, its tag, and the fields an emoji or icon adds. */
export function fileForm(blob: Blob, tag: string, extra: Record<string, string | number> = {}): FormData {
	const form = new FormData();
	form.append('file', blob, 'blob');
	form.append('tag', tag);
	for (const [key, value] of Object.entries(extra)) form.append(key, String(value));
	return form;
}

/** The form a print is uploaded with: the fitted picture, its note and the time it was taken. */
export function printForm(image: Blob, note: string, timestamp: string): FormData {
	const form = new FormData();
	form.append('image', image, 'image');
	form.append('note', note);
	form.append('timestamp', timestamp);
	return form;
}
