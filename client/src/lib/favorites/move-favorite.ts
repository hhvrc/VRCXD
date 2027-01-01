import { api } from '#lib/api/client.js';

// Upstream issue 1982: the original's dialog only offers to unfavorite what is already a favorite,
// so changing its group took two visits. VRChat has no move either: it is a remove and then an add.

type Slot = { type: string; name: string };

/** The groups a favorite can move to: the others of its kind. */
export const moveTargets = <T extends Slot>(groups: T[], current: Slot): T[] => groups.filter((group) => group.name !== current.name);

/** Moves a favorite. A refused add puts it back where it was and says why the add was refused. */
export async function moveFavorite(base: string, targetId: string, from: Slot, to: Slot): Promise<void> {
	await api.delete(`${base}/${encodeURIComponent(targetId)}`);
	try {
		await api.post(base, { type: to.type, targetId, group: to.name });
	} catch (err) {
		// A favorite VRChat holds in no group has no name to go back to.
		if (from.name) await api.post(base, { type: from.type, targetId, group: from.name });
		throw err;
	}
}
