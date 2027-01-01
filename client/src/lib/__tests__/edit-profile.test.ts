import { describe, expect, test } from 'vitest';
import { chooseTheme, clearTheme, draftFrom, emptyDraft, normalizeColor, profilePatch, themeHexColor, userPatch, type EditProfileData, type SelfProfile } from '../content/edit-profile.js';

const self: SelfProfile = {
	bio: 'Hello',
	bioLinks: ['https://example.com'],
	bannerColor: '112233',
	bannerUrl: 'https://example.com/banner.png',
	bannerType: 'customImage',
	iconUrl: 'https://example.com/icon.png',
	themes: [{ id: 'thm_1', name: 'Night', buttonColor: '#AABBCC', iconColor: 'bad', subtextColor: '010203' }],
	themeId: 'thm_1',
	backgroundType: 'gradient',
	backgroundGradientTop: '000000',
	backgroundGradientBottom: 'ffffff'
};
const data: EditProfileData = {
	status: 'active',
	statusDescription: 'Around',
	pronouns: 'they/them',
	statusHistory: [],
	iconUrl: 'https://example.com/icon.png',
	currentAvatarThumbnailImageUrl: '',
	isModerator: false,
	isVrcPlus: false,
	languages: ['eng'],
	profile: self,
	languageOptions: {}
};

// The original's EditProfileDialog: the draft it opens with and what its save sends.
describe('the edit profile draft', () => {
	test('opens from the self profile, falling back to the account', () => {
		const draft = draftFrom(data);

		expect(draft).toMatchObject({ status: 'active', statusDescription: 'Around', pronouns: 'they/them', bio: 'Hello', bannerType: 'customImage', themeName: 'Night', backgroundType: 'gradient', languages: ['eng'] });
		expect(draft.bioLinks).not.toBe(self.bioLinks);
	});

	test('reads a missing banner type as a colour and a missing background as none', () => {
		const draft = draftFrom({ ...data, profile: {} });

		expect(draft.bannerType).toBe('color');
		expect(draft.backgroundType).toBe('default');
		expect(draft.themeName).toBe('');
	});

	test('starts blank with the status the sidebar knows', () => {
		expect(emptyDraft({ status: 'busy', statusDescription: 'Working' })).toMatchObject({ status: 'busy', statusDescription: 'Working', bio: '', themes: [], backgroundType: 'default' });
	});
});

describe('what a save sends', () => {
	test('nothing when nothing changed', () => {
		const draft = draftFrom(data);

		expect(userPatch(data, draft)).toEqual({});
		expect(profilePatch(self, draft)).toEqual({});
	});

	test('the account fields that changed go to PUT me', () => {
		const draft = { ...draftFrom(data), status: 'busy', pronouns: 'she/her' };

		expect(userPatch(data, draft)).toEqual({ status: 'busy', pronouns: 'she/her' });
	});

	test('upstream #27 the editor reads the bio and links and sends changes with the profile', () => {
		expect(draftFrom(data)).toMatchObject({ bio: 'Hello', bioLinks: ['https://example.com'] });
		const draft = { ...draftFrom(data), bio: 'Hi', bioLinks: ['https://example.org'], iconUrl: '', bannerUrl: 'https://example.com/new.png' };

		expect(profilePatch(self, draft)).toEqual({ bio: 'Hi', bioLinks: ['https://example.org'], userIcon: '', bannerCustomUrl: 'https://example.com/new.png' });
	});

	test('upstream #115 changing or clearing the VRC+ icon sends the userIcon field', () => {
		for (const iconUrl of ['https://example.com/other.png', '']) {
			expect(profilePatch(self, { ...draftFrom(data), iconUrl })).toEqual({ userIcon: iconUrl });
		}
	});

	test('an avatar banner takes along neither the custom image nor the colour', () => {
		const draft = { ...draftFrom(data), bannerType: 'avatarBanner', bannerColor: '445566', bannerUrl: '' };

		expect(profilePatch(self, draft)).toEqual({ bannerType: 'avatarBanner' });
	});

	test('a colour banner takes along the colour but not the custom image', () => {
		const draft = { ...draftFrom(data), bannerType: 'color', bannerColor: '445566', bannerUrl: '' };

		expect(profilePatch(self, draft)).toEqual({ bannerType: 'color', bannerColor: '445566' });
	});

	test('a custom image banner takes along the image but not the colour', () => {
		const draft = { ...draftFrom({ ...data, profile: { ...self, bannerType: 'color' } }), bannerType: 'customImage', bannerColor: '445566', bannerUrl: 'https://example.com/new.png' };

		expect(profilePatch({ ...self, bannerType: 'color' }, draft)).toEqual({ bannerType: 'customImage', bannerCustomUrl: 'https://example.com/new.png' });
	});

	test('a field that became undefined is left out, as JSON leaves it out', () => {
		const draft = { ...draftFrom(data), backgroundTextureId: undefined, themeId: undefined };

		expect(profilePatch(self, draft)).toEqual({});
	});
});

describe('colours and themes', () => {
	test('a colour is six hex digits without the #, or nothing', () => {
		expect(normalizeColor('#AABBCC')).toBe('aabbcc');
		expect(normalizeColor('abc')).toBe('');
		expect(normalizeColor(undefined)).toBe('');
		expect(themeHexColor('aabbcc')).toBe('#aabbcc');
		expect(themeHexColor('')).toBe('#ffffff');
	});

	test('choosing a theme takes its name and colours, clearing it empties them', () => {
		const draft = draftFrom(data);
		clearTheme(draft);
		expect(draft).toMatchObject({ themeId: '', themeName: '', themeButtonColor: '', themeIconColor: '', themeSubtextColor: '' });

		chooseTheme(draft, 'thm_1');
		expect(draft).toMatchObject({ themeId: 'thm_1', themeName: 'Night', themeButtonColor: 'aabbcc', themeIconColor: '', themeSubtextColor: '010203' });
	});
});
