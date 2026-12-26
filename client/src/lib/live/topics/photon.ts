import type { TopicCodec } from '#lib/api/topics.svelte.js';
import type { LobbyPatch } from '#lib/gen/vrcx_live_pb.js';

export type PhotonJoin = {
	joinTime?: string | null;
	hasInstantiated: boolean;
	inVrMode?: boolean | null;
	avatarEyeHeight?: number | null;
	canModerateInstance?: boolean | null;
	groupOnNameplate?: string | null;
	showGroupBadgeToOthers?: boolean | null;
	showSocialRank?: boolean | null;
	useImpostorAsFallback?: boolean | null;
	platform?: string | null;
};

export type PhotonPlayer = { photonId: number; userId?: string | null; displayName?: string | null; isMaster: boolean; join?: PhotonJoin | null };

export type PhotonAvatar = {
	id?: string | null;
	name?: string | null;
	description?: string | null;
	authorId?: string | null;
	authorName?: string | null;
	releaseStatus?: string | null;
	imageUrl?: string | null;
	thumbnailImageUrl?: string | null;
};

export type PhotonEvent = {
	createdAt: string;
	type: string;
	text?: string | null;
	color?: string | null;
	photonId?: number | null;
	displayName: string;
	userId: string;
	isMaster: boolean;
	isModerator?: boolean | null;
	avatar?: PhotonAvatar | null;
	platform?: string | null;
	status?: string | null;
	previousStatus?: string | null;
	statusDescription?: string | null;
	previousStatusDescription?: string | null;
	groupId?: string | null;
	groupName?: string | null;
	previousGroupId?: string | null;
	previousGroupName?: string | null;
	shortName?: string | null;
	location?: string | null;
	worldName?: string | null;
	imageUrl?: string | null;
	fileId?: string | null;
};

export type PhotonTimeout = { userId: string; displayName: string; time: number; rawTime: number };

export type PhotonSnapshot = {
	enabled: boolean;
	location?: string | null;
	master: number;
	currentUser: number;
	players: PhotonPlayer[];
	timeouts: PhotonTimeout[];
	events: PhotonEvent[];
	previousEvents: PhotonEvent[];
};

function patch(rows: PhotonEvent[], change?: LobbyPatch): PhotonEvent[] | undefined {
	if (!change) return rows;
	if (change.keep < 0 || change.keep > rows.length) return undefined;
	return [...change.prepend, ...rows.slice(0, change.keep)];
}

export const photonCodec: TopicCodec<PhotonSnapshot> = {
	snapshot(payload) {
		if (payload.case !== 'photon' || !payload.value.state) return undefined;
		const { state, events, previousEvents } = payload.value;
		return { ...state, events, previousEvents };
	},
	delta(before, payload) {
		if (payload.case !== 'photon') return undefined;
		const events = patch(before.events, payload.value.events);
		const previousEvents = patch(before.previousEvents, payload.value.previousEvents);
		if (!events || !previousEvents) return undefined;
		return { ...(payload.value.state ?? before), events, previousEvents };
	}
};
