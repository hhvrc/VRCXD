import { describe, expect, it } from 'vitest';
import {
	applyDrop,
	canSaveGroups,
	createDefaultGroups,
	groupKey,
	parseGroup,
	renameGroup,
	ringSlots,
	segmentPath,
	serializeGroup,
	writeGroups,
	type SlotGroup
} from '#lib/content/item-slots.js';

const groups = (...ids: string[][]): SlotGroup[] => ids.map((list, i) => ({ name: `Custom ${i + 1}`, ids: list }));
const nine = Array.from({ length: 9 }, (_, i) => `inv_${i}`);

// Upstream 71e5dce7's ItemSlotsDialog: VRChat's custom emoji and sticker groups in its registry.
describe('the emoji and sticker slot groups', () => {
	it('stops writing groups when the PC changes during a save', async () => {
		const writes: string[] = [];
		const saved = await writeGroups('usr_me', 'emoji', createDefaultGroups(), () => !writes.length, async (key) => { writes.push(key); });
		expect(saved).toBe(false);
		expect(writes).toEqual([groupKey('usr_me', 'emoji', 0)]);
	});

	it("names VRChat's PlayerPrefs keys per kind and group", () => {
		expect(groupKey('usr_me', 'emoji', 0)).toBe('usr_me_UI.Emojis.CustomGroup0');
		expect(groupKey('usr_me', 'sticker', 2)).toBe('usr_me_UI.Stickers.CustomGroup2');
	});

	it("reads a stored group without Unity's trailing NULs or repeated ids, and falls back when it can't", () => {
		expect(parseGroup('{"name":"Faves","ids":["inv_a","inv_b","inv_a"]}\0', 0)).toEqual({ name: 'Faves', ids: ['inv_a', 'inv_b'] });
		expect(parseGroup('{"name":"","ids":"nope"}\0\0', 1)).toEqual({ name: 'Custom 2', ids: [] });
		expect(parseGroup('{broken', 2)).toEqual({ name: 'Custom 3', ids: [] });
		expect(parseGroup(null, 0)).toEqual({ name: 'Custom 1', ids: [] });
		expect(createDefaultGroups()).toEqual(groups([], [], []));
	});

	it('writes the JSON the game reads, a blank name as its default', () => {
		expect(serializeGroup({ name: '  ', ids: ['inv_a'] }, 1)).toBe('{"name":"Custom 2","ids":["inv_a"]}');
		expect(serializeGroup({ name: ' Mine ', ids: [] }, 0)).toBe('{"name":"Mine","ids":[]}');
	});

	it('saves only a changed set with no group over nine, and never while the game runs', () => {
		expect(canSaveGroups(groups(['a']), true, false)).toBe(true);
		expect(canSaveGroups(groups(['a']), false, false)).toBe(false);
		expect(canSaveGroups(groups(['a']), true, true)).toBe(false);
		expect(canSaveGroups(groups([...nine, 'x']), true, false)).toBe(false);
	});
});

describe('dragging into the slot groups', () => {
	it('adds a palette item at the end through the centre and onto a slot by replacing it', () => {
		const start = groups(['a', 'b'], []);
		expect(applyDrop(start, { itemId: 'c' }, { group: 0 })).toEqual(groups(['a', 'b', 'c'], []));
		expect(applyDrop(start, { itemId: 'c' }, { group: 0, index: 1 })).toEqual(groups(['a', 'c'], []));
		// The groups passed in are left alone.
		expect(start).toEqual(groups(['a', 'b'], []));
	});

	it('refuses an item a group already holds, a tenth through the centre, and a palette item dropped nowhere', () => {
		expect(applyDrop(groups(['a']), { itemId: 'a' }, { group: 0 })).toBeNull();
		expect(applyDrop(groups(nine), { itemId: 'x' }, { group: 0 })).toBeNull();
		expect(applyDrop(groups(nine), { itemId: 'x' }, { group: 0, index: 8 })?.[0].ids[8]).toBe('x');
		expect(applyDrop(groups(['a']), { itemId: 'x' }, null)).toBeNull();
	});

	it('removes a slot dropped outside every group', () => {
		expect(applyDrop(groups(['a', 'b']), { group: 0, index: 0 }, null)).toEqual(groups(['b']));
	});

	it('reorders within a group, to the end through its centre, and does nothing in place', () => {
		expect(applyDrop(groups(['a', 'b', 'c']), { group: 0, index: 0 }, { group: 0, index: 2 })).toEqual(groups(['b', 'c', 'a']));
		expect(applyDrop(groups(['a', 'b', 'c']), { group: 0, index: 0 }, { group: 0 })).toEqual(groups(['b', 'c', 'a']));
		expect(applyDrop(groups(['a', 'b']), { group: 0, index: 1 }, { group: 0, index: 1 })).toBeNull();
		expect(applyDrop(groups(['a', 'b']), { group: 0, index: 1 }, { group: 0 })).toBeNull();
	});

	it('moves between groups unless the other already has it or is full', () => {
		expect(applyDrop(groups(['a', 'b'], ['c']), { group: 0, index: 0 }, { group: 1 })).toEqual(groups(['b'], ['c', 'a']));
		expect(applyDrop(groups(['a', 'b'], ['c']), { group: 0, index: 0 }, { group: 1, index: 0 })).toEqual(groups(['b'], ['a']));
		expect(applyDrop(groups(['a'], ['a']), { group: 0, index: 0 }, { group: 1 })).toBeNull();
		expect(applyDrop(groups(['x'], nine), { group: 0, index: 0 }, { group: 1 })).toBeNull();
	});

	it('renames without touching the other groups', () => {
		expect(renameGroup(groups([]), 0, 'New')).toEqual([{ name: 'New', ids: [] }]);
	});
});

describe('the radial ring', () => {
	it('puts the Back segment at the top and the items clockwise after it', () => {
		const slots = ringSlots({ name: 'g', ids: ['a', 'b', 'c'] });
		expect(slots.map((s) => s.id)).toEqual(['a', 'b', 'c']);
		// Four segments: Back at the top, then right, bottom and left.
		expect(slots[0].x).toBeCloseTo(204);
		expect(slots[0].y).toBeCloseTo(120);
		expect(slots[1].x).toBeCloseTo(120);
		expect(slots[1].y).toBeCloseTo(204);
		expect(slots[2].x).toBeCloseTo(36);
		expect(segmentPath(0, 1)).toContain('a 118 118 0 1 0 236 0');
		expect(segmentPath(1, 2)).toMatch(/^M .* A 118 118 0 0 1 .* Z$/);
	});
});
