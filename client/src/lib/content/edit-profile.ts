// The original's EditProfileDialog's working copy and what its save sends: the self profile as
// the server reads it, the dialog's draft of it, and the two requests made from the difference.

export type Theme = { id: string; name: string; buttonColor?: string | null; iconColor?: string | null; subtextColor?: string | null };

export type SelfProfile = {
	status?: string;
	statusDescription?: string;
	pronouns?: string;
	bio?: string;
	bioLinks?: string[];
	bannerColor?: string;
	bannerUrl?: string;
	bannerType?: string;
	userIcon?: string;
	iconUrl?: string;
	themes?: Theme[];
	themeId?: string;
	themeButtonColor?: string;
	themeIconColor?: string;
	themeSubtextColor?: string;
	backgroundType?: string;
	backgroundTextureId?: string;
	backgroundGradientBottom?: string;
	backgroundGradientTop?: string;
	nameplateEffect?: string;
	profileEffect?: string;
	iconFrame?: string;
};

/** GET profile: the account's own fields, the self profile and the choices the dialog offers. */
export type EditProfileData = {
	status: string;
	statusDescription: string;
	pronouns: string;
	statusHistory: string[];
	iconUrl?: string | null;
	bannerUrl?: string | null;
	bannerType?: string | null;
	currentAvatarThumbnailImageUrl: string;
	isModerator: boolean;
	isVrcPlus: boolean;
	languages: string[];
	profile: SelfProfile;
	languageOptions: Record<string, string>;
	profileDefaults?: Record<string, string> | null;
};

/** The dialog's working copy, the original's editProfileDialog. */
export type ProfileDraft = {
	status: string;
	statusDescription: string;
	pronouns: string;
	bio: string;
	bioLinks: string[];
	bannerColor?: string;
	bannerUrl?: string;
	bannerType?: string;
	iconUrl?: string | null;
	themes: Theme[];
	themeId?: string;
	themeName: string;
	themeButtonColor?: string;
	themeIconColor?: string;
	themeSubtextColor?: string;
	backgroundType?: string;
	backgroundTextureId?: string;
	backgroundGradientBottom?: string;
	backgroundGradientTop?: string;
	nameplateEffect?: string;
	profileEffect?: string;
	iconFrame?: string;
	languages: string[];
};

/** The fields a colour picker edits. */
export type ColorField = 'bannerColor' | 'backgroundGradientTop' | 'backgroundGradientBottom' | 'themeButtonColor' | 'themeIconColor' | 'themeSubtextColor';

/** The draft as the dialog opens, before the profile is read: the status the sidebar knows, the rest blank. */
export function emptyDraft(me?: { status?: string; statusDescription?: string } | null): ProfileDraft {
	return {
		status: me?.status ?? '',
		statusDescription: me?.statusDescription ?? '',
		pronouns: '',
		bio: '',
		bioLinks: [],
		bannerColor: '',
		bannerUrl: '',
		bannerType: '',
		iconUrl: '',
		themes: [],
		themeId: '',
		themeName: '',
		themeButtonColor: '',
		themeIconColor: '',
		themeSubtextColor: '',
		backgroundType: 'default',
		backgroundTextureId: '',
		backgroundGradientBottom: '',
		backgroundGradientTop: '',
		nameplateEffect: '',
		profileEffect: '',
		iconFrame: '',
		languages: []
	};
}

/** The original's showEditProfileDialog: the draft filled from the profile, the self profile first. */
export function draftFrom(data: EditProfileData): ProfileDraft {
	const ref = data.profile;
	const themes = ref.themes ?? [];
	return {
		status: ref.status ?? data.status,
		statusDescription: ref.statusDescription ?? data.statusDescription,
		pronouns: ref.pronouns ?? data.pronouns,
		bio: ref.bio ?? '',
		bioLinks: (ref.bioLinks ?? []).slice(),
		bannerColor: ref.bannerColor,
		bannerUrl: ref.bannerUrl,
		bannerType: ref.bannerType || 'color',
		iconUrl: data.iconUrl,
		themes,
		themeId: ref.themeId,
		themeName: themes.find((theme) => theme.id === ref.themeId)?.name ?? '',
		themeButtonColor: ref.themeButtonColor,
		themeIconColor: ref.themeIconColor,
		themeSubtextColor: ref.themeSubtextColor,
		backgroundType: ref.backgroundType || 'default',
		backgroundTextureId: ref.backgroundTextureId,
		backgroundGradientBottom: ref.backgroundGradientBottom,
		backgroundGradientTop: ref.backgroundGradientTop,
		nameplateEffect: ref.nameplateEffect,
		profileEffect: ref.profileEffect,
		iconFrame: ref.iconFrame,
		languages: data.languages
	};
}

/** A colour as VRChat keeps it: six lower-case hex digits without the #, or '' for anything else. */
export function normalizeColor(value: unknown): string {
	const hex = String(value ?? '')
		.trim()
		.replace(/^#/, '')
		.toLowerCase();
	return /^[0-9a-f]{6}$/.test(hex) ? hex : '';
}

/** A colour for a picker or a swatch: #rrggbb, white when there is none. */
export function themeHexColor(value: unknown): string {
	const normalized = normalizeColor(value);
	return normalized ? `#${normalized}` : '#ffffff';
}

/** No theme chosen: its id, name and three colours cleared. */
export function clearTheme(draft: ProfileDraft) {
	draft.themeId = '';
	draft.themeName = '';
	draft.themeButtonColor = '';
	draft.themeIconColor = '';
	draft.themeSubtextColor = '';
}

/** A theme from the list chosen: its name and colours into the draft. */
export function chooseTheme(draft: ProfileDraft, id: string) {
	draft.themeId = id;
	const theme = draft.themes.find((o) => o.id === id);
	if (!theme) return;
	draft.themeName = theme.name;
	draft.themeButtonColor = normalizeColor(theme.buttonColor);
	draft.themeIconColor = normalizeColor(theme.iconColor);
	draft.themeSubtextColor = normalizeColor(theme.subtextColor);
}

const sameList = (a: readonly string[] | undefined, b: readonly string[] | undefined) => !!a && !!b && a.length === b.length && a.every((value, i) => value === b[i]);

/** PUT me: the status, its text and the pronouns that changed. */
export function userPatch(data: EditProfileData, draft: ProfileDraft): { status?: string; statusDescription?: string; pronouns?: string } {
	const patch: { status?: string; statusDescription?: string; pronouns?: string } = {};
	if (draft.status !== data.status) patch.status = draft.status;
	if (draft.statusDescription !== data.statusDescription) patch.statusDescription = draft.statusDescription;
	if (draft.pronouns !== data.pronouns) patch.pronouns = draft.pronouns;
	return patch;
}

/**
 * PUT profile: the self profile fields that changed, as the original's saveEditProfile sends them.
 * A banner type that changes takes along only the banner field it uses: an avatar banner neither
 * the custom image nor the colour, a colour no custom image, a custom image no colour.
 */
export function profilePatch(self: SelfProfile, draft: ProfileDraft): Record<string, unknown> {
	const patch: Record<string, unknown> = {};
	if (draft.bio !== self.bio) patch.bio = draft.bio;
	if (!sameList(draft.bioLinks, self.bioLinks)) patch.bioLinks = draft.bioLinks;
	if (draft.bannerColor !== self.bannerColor) patch.bannerColor = draft.bannerColor;
	if (draft.bannerUrl !== self.bannerUrl) patch.bannerCustomUrl = draft.bannerUrl;
	if (draft.bannerType !== self.bannerType) {
		patch.bannerType = draft.bannerType;
		if (draft.bannerType === 'avatarBanner') {
			delete patch.bannerCustomUrl;
			delete patch.bannerColor;
		}
		if (draft.bannerType === 'color') delete patch.bannerCustomUrl;
		if (draft.bannerType === 'customImage') delete patch.bannerColor;
	}
	if (draft.iconUrl !== self.iconUrl) patch.userIcon = draft.iconUrl;
	if (draft.themeId !== self.themeId) patch.themeId = draft.themeId;
	if (draft.backgroundType !== self.backgroundType) patch.backgroundType = draft.backgroundType;
	if (draft.backgroundTextureId !== self.backgroundTextureId) patch.backgroundTextureId = draft.backgroundTextureId;
	if (draft.backgroundGradientBottom !== self.backgroundGradientBottom) patch.backgroundGradientBottom = draft.backgroundGradientBottom;
	if (draft.backgroundGradientTop !== self.backgroundGradientTop) patch.backgroundGradientTop = draft.backgroundGradientTop;
	if (draft.nameplateEffect !== self.nameplateEffect) patch.nameplateEffect = draft.nameplateEffect;
	if (draft.profileEffect !== self.profileEffect) patch.profileEffect = draft.profileEffect;
	if (draft.iconFrame !== self.iconFrame) patch.iconFrame = draft.iconFrame;
	// JSON leaves out what is undefined, as the original's request did.
	for (const key of Object.keys(patch)) if (patch[key] === undefined) delete patch[key];
	return patch;
}
