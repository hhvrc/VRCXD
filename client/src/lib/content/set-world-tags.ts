// The original's SetWorldTagsDialog without its requests: what the dialog shows for a world's
// tags and abilities, and what saving it sends.
import { replaceBioSymbols } from '../helpers/format.js';

/** A checkbox and its tag. A content, AI or world setting box is ticked when the world has the tag. */
const TICKED = {
	contentHorror: 'content_horror',
	contentGore: 'content_gore',
	contentViolence: 'content_violence',
	contentAdult: 'content_adult',
	contentSex: 'content_sex',
	aiAssets: 'ai_assets',
	aiCode: 'ai_code',
	aiOther: 'ai_other',
	aiNone: 'ai_none',
	debugAllowed: 'debug_allowed',
	avatarScalingDisabled: 'feature_avatar_scaling_disabled',
	focusViewDisabled: 'feature_focus_view_disabled'
} as const;

/** The default content settings, ticked unless the world has the tag that disables them. */
const UNTICKED_BY = {
	emoji: 'feature_emoji_disabled',
	stickers: 'feature_stickers_disabled',
	pedestals: 'feature_pedestals_disabled',
	prints: 'feature_prints_disabled',
	drones: 'feature_drones_disabled',
	items: 'feature_props_disabled',
	thirdPerson: 'feature_third_person_view_disabled'
} as const;

const CONTENT_BOXES = ['horror', 'gore', 'violence', 'adult', 'sex'];

export type WorldTagsForm = Record<keyof typeof TICKED | keyof typeof UNTICKED_BY | 'propMovement', boolean> & {
	authorTags: string;
	/** Content tags without a box, which go back as they were. */
	contentTags: string;
	aiDisclosure: string;
};

export type WorldTagsWorld = { tags?: readonly string[] | null; disabledPropAbilities?: readonly string[] | null; aiDisclosure?: string | null };

export function worldTagsForm(world: WorldTagsWorld): WorldTagsForm {
	const tags = world.tags ?? [];
	const author: string[] = [];
	const content: string[] = [];
	for (const tag of tags) {
		if (tag.startsWith('author_tag_')) author.unshift(tag.substring(11));
		if (tag.startsWith('content_')) content.unshift(tag.substring(8));
	}
	const boxes = (map: Record<string, string>, ticked: boolean) => Object.fromEntries(Object.entries(map).map(([box, tag]) => [box, tags.includes(tag) === ticked]));
	return {
		...(boxes(TICKED, true) as Record<keyof typeof TICKED, boolean>),
		...(boxes(UNTICKED_BY, false) as Record<keyof typeof UNTICKED_BY, boolean>),
		propMovement: !world.disabledPropAbilities?.includes('player_movement'),
		authorTags: author.toString(),
		contentTags: content.toString(),
		aiDisclosure: replaceBioSymbols(world.aiDisclosure)
	};
}

export function worldTagsSave(form: WorldTagsForm, world: WorldTagsWorld): { tags: string[]; disabledPropAbilities: string[]; aiDisclosure?: string } {
	const tags: string[] = [];
	for (const tag of form.authorTags.trim().split(',')) if (tag) tags.unshift(`author_tag_${tag}`);
	for (const tag of form.contentTags.trim().split(',')) if (tag && !CONTENT_BOXES.includes(tag)) tags.unshift(`content_${tag}`);
	for (const [box, tag] of Object.entries(TICKED)) if (form[box as keyof typeof TICKED]) tags.unshift(tag);
	for (const [box, tag] of Object.entries(UNTICKED_BY)) if (!form[box as keyof typeof UNTICKED_BY]) tags.unshift(tag);
	const disabledPropAbilities = (world.disabledPropAbilities ?? []).filter((ability) => !(form.propMovement && ability === 'player_movement'));
	if (!form.propMovement && !disabledPropAbilities.includes('player_movement')) disabledPropAbilities.unshift('player_movement');
	// The disclosure is sent only when it was changed.
	const aiDisclosure = replaceBioSymbols(form.aiDisclosure);
	return { tags, disabledPropAbilities, ...(aiDisclosure !== replaceBioSymbols(world.aiDisclosure) ? { aiDisclosure } : {}) };
}
