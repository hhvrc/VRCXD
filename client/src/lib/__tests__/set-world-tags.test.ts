import { describe, expect, test } from 'vitest';
import { worldTagsForm, worldTagsSave } from '../content/set-world-tags.js';

const WORLD = {
	tags: ['author_tag_cozy', 'content_gore', 'content_custom', 'feature_prints_disabled', 'debug_allowed', 'ai_code', 'system_approved'],
	disabledPropAbilities: ['player_movement'],
	aiDisclosure: 'Textures＃1'
};

describe('the set world tags dialog', () => {
	test('upstream #925 stickers and focus view round-trip with opposite checkbox meanings', () => {
		const world = { tags: ['feature_focus_view_disabled', 'feature_stickers_disabled'] };
		const form = worldTagsForm(world);
		expect(form).toMatchObject({ focusViewDisabled: true, stickers: false });
		expect(worldTagsSave(form, world).tags.sort()).toEqual(world.tags);
		expect(worldTagsSave({ ...form, focusViewDisabled: false, stickers: true }, world).tags).toEqual([]);
	});

	test('shows what the world has', () => {
		const form = worldTagsForm(WORLD);
		expect(form).toMatchObject({ contentGore: true, contentAdult: false, debugAllowed: true, prints: false, emoji: true, propMovement: false });
		expect(form).toMatchObject({ aiCode: true, aiAssets: false, aiOther: false, aiNone: false, aiDisclosure: 'Textures#1' });
		expect(form.authorTags).toBe('cozy');
	});

	test('saves what it was given, keeping custom content tags and leaving an unchanged disclosure out', () => {
		expect(worldTagsSave(worldTagsForm(WORLD), WORLD)).toEqual({
			tags: ['feature_prints_disabled', 'debug_allowed', 'ai_code', 'content_gore', 'content_custom', 'author_tag_cozy'],
			disabledPropAbilities: ['player_movement']
		});
	});

	test('saves the AI tags and a changed disclosure, which can be emptied', () => {
		const form = { ...worldTagsForm({}), aiAssets: true, aiCode: true, aiOther: true, aiNone: true, aiDisclosure: 'made with care' };
		expect(worldTagsSave(form, {})).toEqual({ tags: ['ai_none', 'ai_other', 'ai_code', 'ai_assets'], disabledPropAbilities: [], aiDisclosure: 'made with care' });
		expect(worldTagsSave({ ...worldTagsForm(WORLD), aiDisclosure: '' }, WORLD).aiDisclosure).toBe('');
	});

	test('player movement is added and removed from the disabled abilities', () => {
		expect(worldTagsSave({ ...worldTagsForm(WORLD), propMovement: true }, WORLD).disabledPropAbilities).toEqual([]);
		expect(worldTagsSave({ ...worldTagsForm({}), propMovement: false }, {}).disabledPropAbilities).toEqual(['player_movement']);
	});
});
