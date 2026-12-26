// The original's ItemSlotsDialog (upstream 71e5dce7, src/views/Tools/dialogs/ItemSlotsDialog): VRChat
// keeps three custom groups of emojis or stickers for its radial menu in its PlayerPrefs, as
// `<userId>_UI.Emojis.CustomGroup<0-2>` (`UI.Stickers` for stickers), each a JSON text
// {"name": "...", "ids": [inventory item ids]} that Unity ends with NUL bytes. A group holds up to
// nine. These are the parsing, the key names and the placement rules of its drag and drop, kept
// out of the component so they can be tested.

export type SlotKind = 'emoji' | 'sticker';
export type SlotGroup = { name: string; ids: string[] };

export const MAX_SLOTS_PER_GROUP = 9;
export const GROUP_COUNT = 3;
/** The registry kind the original writes the groups as: binary, which is how Unity keeps a string. */
export const REGISTRY_BINARY = 3;

const REGISTRY_GROUP: Record<SlotKind, string> = { emoji: 'Emojis', sticker: 'Stickers' };

export const defaultGroupName = (index: number): string => `Custom ${index + 1}`;

export const createDefaultGroups = (): SlotGroup[] => Array.from({ length: GROUP_COUNT }, (_, i) => ({ name: defaultGroupName(i), ids: [] }));

/** getGroupKey: the PlayerPrefs key of one group. */
export const groupKey = (userId: string, kind: SlotKind, index: number): string => `${userId}_UI.${REGISTRY_GROUP[kind]}.CustomGroup${index}`;

/** parseGroup: a stored group, without Unity's trailing NULs and repeated ids; the default when it can't be read. */
export function parseGroup(value: unknown, index: number): SlotGroup {
	const fallback = { name: defaultGroupName(index), ids: [] };
	if (value === null || value === undefined || value === '') return fallback;
	try {
		const parsed = JSON.parse(String(value).replace(/\0+$/, ''));
		const ids: unknown[] = Array.isArray(parsed?.ids) ? parsed.ids : [];
		return { name: typeof parsed?.name === 'string' && parsed.name ? parsed.name : fallback.name, ids: [...new Set(ids.filter((id): id is string => typeof id === 'string'))] };
	} catch {
		// The original logs and falls back the same way; a broken value is overwritten on save.
		return fallback;
	}
}

/** What save writes for a group: a blank name becomes its default, as the original's save. */
export function serializeGroup(group: SlotGroup, index: number): string {
	return JSON.stringify({ name: group.name.trim() || defaultGroupName(index), ids: group.ids });
}

/** canSave: something changed, the game is closed and no group holds more than nine. */
export const canSaveGroups = (groups: SlotGroup[], dirty: boolean, gameRunning: boolean): boolean =>
	dirty && !gameRunning && groups.every((group) => group.ids.length <= MAX_SLOTS_PER_GROUP);

/** Where a drag starts: an item from the palette, or a slot of a group. */
export type DragSource = { itemId: string } | { group: number; index: number };
/** Where it ends: a slot of a group (index), a group's centre (no index), or outside any group (null). */
export type DropTarget = { group: number; index?: number } | null;

const copy = (groups: SlotGroup[]): SlotGroup[] => groups.map((group) => ({ ...group, ids: [...group.ids] }));

function canPlace(groups: SlotGroup[], groupIndex: number, id: string, index: number | undefined): boolean {
	const { ids } = groups[groupIndex];
	return !ids.includes(id) && (index !== undefined || ids.length < MAX_SLOTS_PER_GROUP);
}

/** place: onto a slot replaces what is there; onto the centre adds at the end. */
function place(ids: string[], id: string, index: number | undefined) {
	if (index === undefined) ids.push(id);
	else ids.splice(index, 1, id);
}

/**
 * applyDrop: the groups after a drop, or null when the drop does nothing (the original's drop
 * animation then sends the item back). A slot dropped outside every group is removed; an item
 * already in a group is not added to it twice; a full group takes no more through its centre.
 */
export function applyDrop(groups: SlotGroup[], source: DragSource, target: DropTarget): SlotGroup[] | null {
	if (!target) {
		if ('itemId' in source) return null;
		const next = copy(groups);
		next[source.group].ids.splice(source.index, 1);
		return next;
	}
	const { group: to, index: targetIndex } = target;
	if (!groups[to]) return null;
	if ('itemId' in source) {
		if (!canPlace(groups, to, source.itemId, targetIndex)) return null;
		const next = copy(groups);
		place(next[to].ids, source.itemId, targetIndex);
		return next;
	}
	const { group: from, index: fromIndex } = source;
	const id = groups[from]?.ids[fromIndex];
	if (id === undefined) return null;
	if (to === from) {
		const toIndex = targetIndex ?? groups[to].ids.length - 1;
		if (toIndex === fromIndex) return null;
		const next = copy(groups);
		next[from].ids.splice(fromIndex, 1);
		next[to].ids.splice(toIndex, 0, id);
		return next;
	}
	if (!canPlace(groups, to, id, targetIndex)) return null;
	const next = copy(groups);
	next[from].ids.splice(fromIndex, 1);
	place(next[to].ids, id, targetIndex);
	return next;
}

export function renameGroup(groups: SlotGroup[], groupIndex: number, name: string): SlotGroup[] {
	const next = copy(groups);
	next[groupIndex].name = name;
	return next;
}

// SlotRadialGroup's ring: segment 0 at the top is VRChat's Back button, the group's items follow
// clockwise, one segment each.
export const RING_SIZE = 240;
export const OUTER_RADIUS = 118;
export const INNER_RADIUS = 50;
export const SLOT_SIZE = 40;
const BACK_ANGLE = -90;
const CENTER = RING_SIZE / 2;
const SLOT_RADIUS = (OUTER_RADIUS + INNER_RADIUS) / 2;

function polar(radius: number, angle: number): [number, number] {
	const radians = (angle * Math.PI) / 180;
	return [CENTER + radius * Math.cos(radians), CENTER + radius * Math.sin(radians)];
}

/** The SVG path of one ring segment when the ring has `count` of them; a whole ring for one. */
export function segmentPath(segment: number, count: number): string {
	if (count === 1) {
		return [
			`M ${CENTER - OUTER_RADIUS} ${CENTER}`,
			`a ${OUTER_RADIUS} ${OUTER_RADIUS} 0 1 0 ${OUTER_RADIUS * 2} 0`,
			`a ${OUTER_RADIUS} ${OUTER_RADIUS} 0 1 0 ${-OUTER_RADIUS * 2} 0`,
			`M ${CENTER - INNER_RADIUS} ${CENTER}`,
			`a ${INNER_RADIUS} ${INNER_RADIUS} 0 1 1 ${INNER_RADIUS * 2} 0`,
			`a ${INNER_RADIUS} ${INNER_RADIUS} 0 1 1 ${-INNER_RADIUS * 2} 0`
		].join(' ');
	}
	const step = 360 / count;
	const middle = BACK_ANGLE + segment * step;
	const start = middle - step / 2;
	const end = middle + step / 2;
	const largeArc = step > 180 ? 1 : 0;
	const [x1, y1] = polar(OUTER_RADIUS, start);
	const [x2, y2] = polar(OUTER_RADIUS, end);
	const [x3, y3] = polar(INNER_RADIUS, end);
	const [x4, y4] = polar(INNER_RADIUS, start);
	return `M ${x1} ${y1} A ${OUTER_RADIUS} ${OUTER_RADIUS} 0 ${largeArc} 1 ${x2} ${y2} L ${x3} ${y3} A ${INNER_RADIUS} ${INNER_RADIUS} 0 ${largeArc} 0 ${x4} ${y4} Z`;
}

/** The centre of a segment, where its item is drawn. */
export function segmentCenter(segment: number, count: number): [number, number] {
	return polar(SLOT_RADIUS, BACK_ANGLE + segment * (360 / count));
}

/** The slots of a group on its ring: each item after the Back segment. */
export function ringSlots(group: SlotGroup): { id: string; index: number; x: number; y: number; path: string }[] {
	const count = group.ids.length + 1;
	return group.ids.map((id, index) => {
		const [x, y] = segmentCenter(index + 1, count);
		return { id, index, x, y, path: segmentPath(index + 1, count) };
	});
}

/** Each group is a separate request. Stop if the selected PC or account changes between writes. */
export async function writeGroups(
	owner: string, kind: SlotKind, groups: SlotGroup[], current: () => boolean,
	write: (key: string, value: string, type: number) => Promise<void>
): Promise<boolean> {
	for (const [index, group] of groups.entries()) {
		if (!current()) return false;
		await write(groupKey(owner, kind, index), serializeGroup(group, index), REGISTRY_BINARY);
	}
	return current();
}
