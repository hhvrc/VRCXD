import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
	allVisibleSelected,
	availableTags,
	contentTagsOf,
	pendingAvatars,
	saveAvatarTags,
	saveMessages,
	splitContentTags,
	tagLabel,
	tagsToSave,
	targetContentTags,
	toggleSelection,
	toggleSelectVisible,
	visibleAvatars,
	type AvatarFilters,
	type SaveIo,
	type TaggedAvatar
} from '../content/set-avatar-tags.js';
import { setAvatarTagsDialog, showSetAvatarTagsDialog } from '../content/set-avatar-tags.svelte.js';
import { tools } from '../nav/tools.js';
import { m } from '../paraglide/messages.js';
import { userDialog } from '../people/user-dialog.svelte.js';

const avatar = (id: string, name: string, tags: string[] = [], rest: Partial<TaggedAvatar> = {}): TaggedAvatar => ({ id, name, tags, releaseStatus: 'private', ...rest });

const own = [
	avatar('avtr_b', 'Bear', ['content_gore', 'author_tag_cute'], { releaseStatus: 'public', updatedAt: '2026-03-01T00:00:00.000Z', createdAt: '2024-01-01T00:00:00.000Z' }),
	avatar('avtr_a', 'ant', [], { updatedAt: '2026-01-01T00:00:00.000Z', createdAt: '2025-01-01T00:00:00.000Z' }),
	avatar('avtr_c', 'Cat', ['content_spooky'], { updatedAt: '2026-02-01T00:00:00.000Z', createdAt: '2023-01-01T00:00:00.000Z' })
];
const all: AvatarFilters = { query: '', releaseStatus: 'all', tag: 'all', sortBy: 'name' };
const ids = (avatars: TaggedAvatar[]) => avatars.map((a) => a.id);

describe('content tags', () => {
	it('are the tags with the content prefix', () => {
		expect(contentTagsOf(own[0])).toEqual(['content_gore']);
		expect(contentTagsOf(undefined)).toEqual([]);
	});

	it('open as ticked known tags and comma separated custom ones', () => {
		expect(splitContentTags({ tags: ['content_sex', 'author_tag_x', 'content_spooky', 'content_horror', 'content_loud'] })).toEqual({
			checked: ['content_sex', 'content_horror'],
			custom: 'spooky, loud'
		});
		expect(splitContentTags(undefined)).toEqual({ checked: [], custom: '' });
	});

	it('target the ticked tags then the custom ones, each once and with the prefix once', () => {
		expect(targetContentTags(['content_gore'], ' spooky, content_loud ,, gore,spooky')).toEqual(['content_gore', 'content_spooky', 'content_loud']);
		expect(targetContentTags([], '')).toEqual([]);
	});

	it('are named by the translation when VRChat knows them and by their own name otherwise', () => {
		expect(tagLabel('content_sex')).toBe(m.dialog_set_avatar_tags_content_sex());
		expect(tagLabel('content_spooky')).toBe('spooky');
	});

	it('offer the known tags and every custom one in use to the tag filter', () => {
		expect(availableTags(own)).toEqual(['content_horror', 'content_gore', 'content_violence', 'content_adult', 'content_sex', 'content_spooky']);
	});
});

describe('visibleAvatars', () => {
	it('searches the name without regard to case', () => {
		expect(ids(visibleAvatars(own, { ...all, query: ' AN ' }))).toEqual(['avtr_a']);
	});

	it('filters by release status', () => {
		expect(ids(visibleAvatars(own, { ...all, releaseStatus: 'public' }))).toEqual(['avtr_b']);
		expect(ids(visibleAvatars(own, { ...all, releaseStatus: 'private' }))).toEqual(['avtr_a', 'avtr_c']);
	});

	it('filters by untagged, tagged or one tag, counting content tags only', () => {
		expect(ids(visibleAvatars(own, { ...all, tag: 'untagged' }))).toEqual(['avtr_a']);
		expect(ids(visibleAvatars(own, { ...all, tag: 'tagged' }))).toEqual(['avtr_b', 'avtr_c']);
		expect(ids(visibleAvatars(own, { ...all, tag: 'content_spooky' }))).toEqual(['avtr_c']);
		expect(ids(visibleAvatars(own, { ...all, tag: 'content_adult' }))).toEqual([]);
	});

	it('sorts by name, or newest first by update or upload', () => {
		expect(ids(visibleAvatars(own, all))).toEqual(['avtr_a', 'avtr_b', 'avtr_c']);
		expect(ids(visibleAvatars(own, { ...all, sortBy: 'update' }))).toEqual(['avtr_b', 'avtr_c', 'avtr_a']);
		expect(ids(visibleAvatars(own, { ...all, sortBy: 'createdAt' }))).toEqual(['avtr_a', 'avtr_b', 'avtr_c']);
	});

	it('leaves the list it was given in its order', () => {
		visibleAvatars(own, all);
		expect(ids(own)).toEqual(['avtr_b', 'avtr_a', 'avtr_c']);
	});
});

describe('selection', () => {
	it('toggles one avatar', () => {
		expect([...toggleSelection(new Set(['avtr_a']), 'avtr_b')]).toEqual(['avtr_a', 'avtr_b']);
		expect([...toggleSelection(new Set(['avtr_a']), 'avtr_a')]).toEqual([]);
	});

	it('Select All takes the visible rows and keeps hidden selected ones', () => {
		const visible = visibleAvatars(own, { ...all, tag: 'tagged' });
		const selected = new Set(['avtr_a']);
		expect(allVisibleSelected(visible, selected)).toBe(false);
		const next = toggleSelectVisible(visible, selected);
		expect([...next].sort()).toEqual(['avtr_a', 'avtr_b', 'avtr_c']);
		expect(allVisibleSelected(visible, next)).toBe(true);
	});

	it('Select None drops the visible rows only', () => {
		const visible = visibleAvatars(own, { ...all, tag: 'tagged' });
		expect([...toggleSelectVisible(visible, new Set(['avtr_a', 'avtr_b', 'avtr_c']))]).toEqual(['avtr_a']);
	});

	it('is not all selected when the filters show nothing', () => {
		expect(allVisibleSelected([], new Set(['avtr_a']))).toBe(false);
	});
});

describe('pendingAvatars', () => {
	it('are the selected avatars whose content tags differ from the target', () => {
		const selected = new Set(['avtr_a', 'avtr_b']);
		expect(ids(pendingAvatars(own, selected, ['content_gore']))).toEqual(['avtr_a']);
		expect(ids(pendingAvatars(own, selected, []))).toEqual(['avtr_b']);
		expect(ids(pendingAvatars(own, selected, ['content_gore', 'content_adult']))).toEqual(['avtr_b', 'avtr_a']);
	});

	it('are none with nothing selected, which disables Save', () => {
		expect(pendingAvatars(own, new Set(), ['content_gore'])).toEqual([]);
	});

	it('ignore the order of the tags', () => {
		const two = [avatar('avtr_x', 'X', ['content_adult', 'content_gore'])];
		expect(pendingAvatars(two, new Set(['avtr_x']), ['content_gore', 'content_adult'])).toEqual([]);
	});
});

describe('saveAvatarTags', () => {
	const notFound = Object.assign(new Error('Avatar not found'), { status: 404 });
	const refused = Object.assign(new Error('VRChat returned an error'), { status: 502 });

	// The dialog's side of a save: saved avatars take their new tags and are deselected, deleted
	// ones leave the list.
	function dialog(avatars: TaggedAvatar[], failing: Record<string, Error> = {}) {
		const state = { avatars, selected: new Set(avatars.map((a) => a.id)), open: true, sent: [] as [string, string[]][] };
		const io: SaveIo<TaggedAvatar> = {
			save: async (a, tags) => {
				state.sent.push([a.id, tags]);
				if (failing[a.id]) throw failing[a.id];
			},
			isDeleted: (err) => (err as { status?: number }).status === 404,
			isOpen: () => state.open,
			onSaved: (a, tags) => {
				state.avatars = state.avatars.map((o) => (o.id === a.id ? { ...o, tags } : o));
				state.selected.delete(a.id);
			},
			onDeleted: (a) => {
				state.avatars = state.avatars.filter((o) => o.id !== a.id);
				state.selected.delete(a.id);
			}
		};
		return { state, io, failing };
	}

	it('sends the target content tags and keeps the other tags', () => {
		expect(tagsToSave(own[0], ['content_adult'])).toEqual(['content_adult', 'author_tag_cute']);
	});

	it('saves every avatar in turn and deselects each', async () => {
		const { state, io } = dialog(own);
		const outcome = await saveAvatarTags(own, ['content_adult'], io);
		expect(outcome).toEqual({ kind: 'complete', saved: 3, skipped: 0 });
		expect(state.sent).toEqual([
			['avtr_b', ['content_adult', 'author_tag_cute']],
			['avtr_a', ['content_adult']],
			['avtr_c', ['content_adult']]
		]);
		expect(state.selected.size).toBe(0);
		expect(pendingAvatars(state.avatars, new Set(ids(state.avatars)), ['content_adult'])).toEqual([]);
		expect(saveMessages(outcome)).toEqual({ warning: undefined, success: m.dialog_set_avatar_tags_save_complete({ count: 3 }) });
	});

	it('skips a deleted avatar, drops it from the list and counts it', async () => {
		const { state, io } = dialog(own, { avtr_a: notFound });
		const outcome = await saveAvatarTags(own, ['content_adult'], io);
		expect(outcome).toEqual({ kind: 'complete', saved: 2, skipped: 1 });
		expect(ids(state.avatars)).toEqual(['avtr_b', 'avtr_c']);
		expect(state.selected.size).toBe(0);
		expect(saveMessages(outcome)).toEqual({
			warning: m.dialog_set_avatar_tags_skipped_deleted({ count: 1 }),
			success: m.dialog_set_avatar_tags_save_complete({ count: 2 })
		});
	});

	it('pauses on any other error with the unsaved avatars still selected, and resumes from them', async () => {
		const { state, io, failing } = dialog(own, { avtr_a: refused });
		const target = ['content_adult'];
		const paused = await saveAvatarTags(pendingAvatars(state.avatars, state.selected, target), target, io);
		expect(paused).toEqual({ kind: 'paused', saved: 1, skipped: 0, error: refused });
		expect([...state.selected]).toEqual(['avtr_a', 'avtr_c']);
		expect(ids(state.avatars)).toEqual(['avtr_b', 'avtr_a', 'avtr_c']);
		expect(saveMessages(paused)).toEqual({ error: m.dialog_set_avatar_tags_save_paused() });

		// Pressing Save again sends only what is still pending.
		delete failing.avtr_a;
		state.sent = [];
		const resumed = await saveAvatarTags(pendingAvatars(state.avatars, state.selected, target), target, io);
		expect(resumed).toEqual({ kind: 'complete', saved: 2, skipped: 0 });
		expect(state.sent.map(([id]) => id)).toEqual(['avtr_a', 'avtr_c']);
		expect(state.selected.size).toBe(0);
	});

	it('stops quietly when the dialog is closed part-way', async () => {
		const { state, io } = dialog(own);
		const save = io.save;
		io.save = async (a, tags) => {
			await save(a, tags);
			state.open = false;
		};
		const outcome = await saveAvatarTags(own, ['content_adult'], io);
		expect(outcome).toEqual({ kind: 'closed', saved: 1, skipped: 0 });
		expect(state.sent).toHaveLength(1);
		expect(saveMessages(outcome)).toEqual({});
	});
});

describe('the Tools-hosted dialog', () => {
	beforeEach(() => setAvatarTagsDialog.close());

	it('is a tool under Other', () => {
		const tool = tools.find((t) => t.key === 'set-avatar-tags');
		expect(tool).toMatchObject({ category: 'other', kind: 'dialog', icon: 'ri-price-tag-3-line' });
		expect(tool?.title).toBe(m.view_tools_other_set_avatar_tags());
		expect(tool?.description).toBe(m.view_tools_other_set_avatar_tags_description());
	});

	it('opens from Tools with no avatar selected', () => {
		setAvatarTagsDialog.show();
		expect(setAvatarTagsDialog.open).toBe(true);
		expect(setAvatarTagsDialog.avatarId).toBe('');
	});

	it("the avatar pop-up's edit tags closes the pop-up, goes to Tools and opens it with that avatar", () => {
		userDialog.openAvatar('avtr_a');
		const go = vi.fn();
		showSetAvatarTagsDialog({ id: 'avtr_a', tags: ['content_gore'] }, go);
		expect(userDialog.isOpen).toBe(false);
		expect(go).toHaveBeenCalledWith('/tools');
		expect(setAvatarTagsDialog.open).toBe(true);
		expect(setAvatarTagsDialog.avatarId).toBe('avtr_a');
		expect(setAvatarTagsDialog.tags).toEqual(['content_gore']);
	});

	it('forgets the avatar when closed', () => {
		setAvatarTagsDialog.show('avtr_a', ['content_gore']);
		setAvatarTagsDialog.close();
		expect(setAvatarTagsDialog).toMatchObject({ open: false, avatarId: '', tags: [] });
	});
});
