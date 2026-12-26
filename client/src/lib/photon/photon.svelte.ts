import type { PhotonEvent, PhotonSnapshot } from '#lib/live/topics/photon.js';
export type { PhotonAvatar, PhotonEvent, PhotonJoin, PhotonPlayer, PhotonSnapshot, PhotonTimeout } from '#lib/live/topics/photon.js';
export { PhotonLobby } from '#lib/live/topics/photon.svelte.js';

/** The original's photonEventTableTypeFilterList. */
export const PHOTON_EVENT_TYPES = [
	'Event',
	'OnPlayerJoined',
	'OnPlayerLeft',
	'ChangeAvatar',
	'ChangeStatus',
	'ChangeGroup',
	'PortalSpawn',
	'DeletedPortal',
	'ChatBoxMessage',
	'Moderation',
	'Camera',
	'SpawnEmoji',
	'MasterMigrate'
] as const;

/** What updatePlayerListDebounce read off the lobby for one player: matched by id, else by name. */
export type PhotonMarks = { photonId: number; isMaster: boolean; isModerator: boolean; inVrMode: boolean | null; groupOnNameplate: string; timeoutTime: number };

export function photonMarks(lobby: PhotonSnapshot, userId: string, displayName: string): PhotonMarks {
	let photonId = -1;
	for (const p of lobby.players) {
		if ((p.userId && p.userId === userId) || (p.displayName && p.displayName === displayName)) photonId = p.photonId;
	}
	const player = lobby.players.find((p) => p.photonId === photonId);
	const join = player?.join;
	const timeout = lobby.timeouts.find((t) => t.displayName === displayName);
	return {
		photonId,
		isMaster: lobby.master !== 0 && photonId === lobby.master,
		isModerator: !!join?.canModerateInstance,
		inVrMode: join?.inVrMode ?? null,
		groupOnNameplate: join?.groupOnNameplate ?? '',
		timeoutTime: timeout?.time ?? 0
	};
}

/** The table's search and type filter (PhotonEventTable filterRows). */
export function filterPhotonEvents(rows: PhotonEvent[], query: string, types: readonly string[]): PhotonEvent[] {
	const q = query.trim().toLowerCase();
	const set = new Set(types);
	return rows.filter((row) => {
		if (set.size && !set.has(row.type)) return false;
		if (!q) return true;
		return (row.displayName ?? '').toLowerCase().includes(q) || (row.text ?? '').toLowerCase().includes(q);
	});
}
