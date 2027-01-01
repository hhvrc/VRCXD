import { m } from '#lib/paraglide/messages.js';

// The original's SetAvatarTagsDialog (src/components/dialogs/AvatarDialog/SetAvatarTagsDialog.vue)
// without its template: which of your avatars the list shows, which are selected, which a save
// would change, and what a save over many avatars does when VRChat refuses one. The dialog
// component holds the state and renders it.

export type TaggedAvatar = {
	id: string;
	name: string;
	thumbnailImageUrl?: string | null;
	releaseStatus?: string | null;
	tags: string[];
	createdAt?: string | null;
	updatedAt?: string | null;
};

/** The content warnings VRChat knows, which the dialog offers as checkboxes: the original's CONTENT_TAGS. */
export const CONTENT_TAGS = ['content_horror', 'content_gore', 'content_violence', 'content_adult', 'content_sex'] as const;

export type ReleaseStatusFilter = 'all' | 'public' | 'private';
/** 'all', 'untagged', 'tagged', or one content tag. */
export type TagFilter = string;
export type SortBy = 'name' | 'update' | 'createdAt';

export type AvatarFilters = { query: string; releaseStatus: ReleaseStatusFilter; tag: TagFilter; sortBy: SortBy };

const isKnown = (tag: string) => (CONTENT_TAGS as readonly string[]).includes(tag);

/** The original's getContentTags. */
export const contentTagsOf = (avatar: { tags?: string[] | null } | null | undefined): string[] => (avatar?.tags ?? []).filter((tag) => tag.startsWith('content_'));

export const stripContentPrefix = (tag: string): string => tag.replace(/^content_/, '');

/** The original's getTagLabel: the translated name of a tag VRChat knows, a custom tag without its prefix. */
export function tagLabel(tag: string): string {
	switch (tag) {
		case 'content_horror':
			return m.dialog_set_avatar_tags_content_horror();
		case 'content_gore':
			return m.dialog_set_avatar_tags_content_gore();
		case 'content_violence':
			return m.dialog_set_avatar_tags_content_violence();
		case 'content_adult':
			return m.dialog_set_avatar_tags_content_adult();
		case 'content_sex':
			return m.dialog_set_avatar_tags_content_sex();
		default:
			return stripContentPrefix(tag);
	}
}

/**
 * What the dialog opens with, as the original's initDialog: the preselected avatar's content tags,
 * the known ones as ticked checkboxes and the rest as the comma separated custom tags.
 */
export function splitContentTags(avatar: { tags?: string[] | null } | null | undefined): { checked: string[]; custom: string } {
	const tags = contentTagsOf(avatar);
	return { checked: tags.filter(isKnown), custom: tags.filter((tag) => !isKnown(tag)).map(stripContentPrefix).join(', ') };
}

/** The original's targetContentTags: the ticked tags, then the custom ones, each once. */
export function targetContentTags(checked: readonly string[], customInput: string): string[] {
	const custom = customInput
		.split(',')
		.map((tag) => stripContentPrefix(tag.trim()))
		.filter(Boolean)
		.map((tag) => `content_${tag}`);
	return [...new Set([...checked, ...custom])];
}

/** The original's availableTags, for the tag filter: the known tags, then every custom one some avatar has. */
export function availableTags(avatars: readonly TaggedAvatar[]): string[] {
	const tags = new Set<string>(CONTENT_TAGS);
	for (const avatar of avatars) for (const tag of contentTagsOf(avatar)) tags.add(tag);
	return [...tags];
}

// The original's compareByName, compareByUpdatedAt and compareByCreatedAt (src/shared/utils/compare.js):
// names ascending, dates newest first, and no order between two rows when either lacks the value.
const newestFirst = (a: string | null | undefined, b: string | null | undefined): number => {
	if (typeof a !== 'string' || typeof b !== 'string') return 0;
	const A = a.toUpperCase();
	const B = b.toUpperCase();
	return A < B ? 1 : A > B ? -1 : 0;
};
const comparators: Record<SortBy, (a: TaggedAvatar, b: TaggedAvatar) => number> = {
	name: (a, b) => (typeof a.name !== 'string' || typeof b.name !== 'string' ? 0 : a.name.localeCompare(b.name)),
	update: (a, b) => newestFirst(a.updatedAt, b.updatedAt),
	createdAt: (a, b) => newestFirst(a.createdAt, b.createdAt)
};

/** The original's visibleAvatars: the search, the release status and the tag filter, then the sort. */
export function visibleAvatars<T extends TaggedAvatar>(avatars: readonly T[], filters: AvatarFilters): T[] {
	const query = filters.query.trim().toLowerCase();
	return avatars
		.filter((avatar) => {
			if (query && !(avatar.name || '').toLowerCase().includes(query)) return false;
			if (filters.releaseStatus !== 'all' && avatar.releaseStatus !== filters.releaseStatus) return false;
			const tags = contentTagsOf(avatar);
			switch (filters.tag) {
				case 'all':
					return true;
				case 'untagged':
					return tags.length === 0;
				case 'tagged':
					return tags.length > 0;
				default:
					return tags.includes(filters.tag);
			}
		})
		.sort(comparators[filters.sortBy]);
}

/** Whether Select All has become Select None: every row the filters show is selected. */
export function allVisibleSelected(visible: readonly TaggedAvatar[], selected: ReadonlySet<string>): boolean {
	return visible.length > 0 && visible.every((avatar) => selected.has(avatar.id));
}

/** The original's toggleSelectVisible: Select All and Select None act on the rows the filters show, and leave the hidden ones as they were. */
export function toggleSelectVisible(visible: readonly TaggedAvatar[], selected: ReadonlySet<string>): Set<string> {
	const ids = new Set(selected);
	const deselect = allVisibleSelected(visible, selected);
	for (const avatar of visible) {
		if (deselect) ids.delete(avatar.id);
		else ids.add(avatar.id);
	}
	return ids;
}

export function toggleSelection(selected: ReadonlySet<string>, avatarId: string): Set<string> {
	const ids = new Set(selected);
	if (!ids.delete(avatarId)) ids.add(avatarId);
	return ids;
}

/**
 * The original's pendingAvatars: the selected avatars whose content tags differ from the target.
 * Save counts these and is disabled with none, and a save paused by an error resumes with the
 * ones still here.
 */
export function pendingAvatars<T extends TaggedAvatar>(avatars: readonly T[], selected: ReadonlySet<string>, target: readonly string[]): T[] {
	return avatars.filter((avatar) => {
		if (!selected.has(avatar.id)) return false;
		const current = contentTagsOf(avatar);
		return current.length !== target.length || !target.every((tag) => current.includes(tag));
	});
}

/** What a save sends for one avatar: the target content tags, then the avatar's other tags untouched. */
export const tagsToSave = (avatar: TaggedAvatar, target: readonly string[]): string[] => [...target, ...avatar.tags.filter((tag) => !tag.startsWith('content_'))];

export type SaveIo<T extends TaggedAvatar> = {
	/** Saves one avatar's tags; rejects as the request does. */
	save: (avatar: T, tags: string[]) => Promise<unknown>;
	/** Whether a rejection means VRChat no longer has the avatar (the original's `err.status === 404`). */
	isDeleted: (err: unknown) => boolean;
	/** False once the dialog was closed: the save stops there, quietly. */
	isOpen: () => boolean;
	/** An avatar was saved with these tags. The dialog applies them and deselects it. */
	onSaved: (avatar: T, tags: string[]) => void;
	/** An avatar turned out to be deleted. The dialog drops it from its list and its selection. */
	onDeleted: (avatar: T) => void;
};

export type SaveOutcome =
	/** Every avatar was saved or skipped. */
	| { kind: 'complete'; saved: number; skipped: number }
	/** Another error stopped the save; the avatars not reached are untouched, so still selected. */
	| { kind: 'paused'; saved: number; skipped: number; error: unknown }
	/** The dialog was closed part-way. */
	| { kind: 'closed'; saved: number; skipped: number };

/**
 * The original's saveSetAvatarTagsDialog loop, one avatar after the other. A deleted avatar (404)
 * is skipped and counted; any other error pauses the save where it is, and pressing Save again
 * resumes with what is still pending, because every saved avatar was deselected as it went.
 */
export async function saveAvatarTags<T extends TaggedAvatar>(avatars: readonly T[], target: readonly string[], io: SaveIo<T>): Promise<SaveOutcome> {
	let saved = 0;
	let skipped = 0;
	for (const avatar of avatars) {
		if (!io.isOpen()) return { kind: 'closed', saved, skipped };
		const tags = tagsToSave(avatar, target);
		try {
			await io.save(avatar, tags);
		} catch (error) {
			if (!io.isDeleted(error)) return { kind: 'paused', saved, skipped, error };
			io.onDeleted(avatar);
			skipped++;
			continue;
		}
		io.onSaved(avatar, tags);
		saved++;
	}
	return { kind: 'complete', saved, skipped };
}

/** The toasts a finished save shows, as the original: a warning for the skipped ones, then how many were updated. */
export function saveMessages(outcome: SaveOutcome): { warning?: string; success?: string; error?: string } {
	if (outcome.kind === 'closed') return {};
	if (outcome.kind === 'paused') return { error: m.dialog_set_avatar_tags_save_paused() };
	return {
		warning: outcome.skipped ? m.dialog_set_avatar_tags_skipped_deleted({ count: outcome.skipped }) : undefined,
		success: m.dialog_set_avatar_tags_save_complete({ count: outcome.saved })
	};
}
