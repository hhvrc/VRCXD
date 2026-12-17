import type { ServerEvent } from '#lib/gen/vrcx_live_pb.js';

// What one live event means for the shared sidebar state (sidebarData) that has no topic yet: the
// account's own profile, the favorite groups and the group instances. The friend list, the
// notifications and the game's instance with its players follow their topics and are not planned here.
// The live stream carries every account's events, so anything about "you" is filtered to the
// signed-in account here.

export type SidebarPlan = {
	/** The friend favorite groups changed. */
	favorites?: boolean;
	/** Your own profile or where you are changed (GET /me, which asks VRChat). */
	me?: boolean;
	/** The open instances in your groups. */
	groups?: boolean;
};

export type SidebarContext = {
	owner: string;
};

/** The profile fields the sidebar shows of the account itself; a change to only others (bio) is not read again. */
const LISTED_FIELDS = ['display_name', 'status', 'trust', 'avatar'];

export function planSidebarEvent(event: ServerEvent, ctx: SidebarContext): SidebarPlan {
	const e = event.event;
	switch (e.case) {
		case 'presence':
			return e.value.userId === ctx.owner ? { me: true } : {};
		case 'user':
			return e.value.userId === ctx.owner && e.value.changed.some((c) => LISTED_FIELDS.includes(c)) ? { me: true } : {};
		case 'visit':
			// Your own move changes your current location; the game's instance is the topic's.
			return e.value.userId === ctx.owner ? { me: true } : {};
		case 'desktop':
			// The PC's agent or the game started or stopped: your current location follows the game
			// while it runs.
			return { me: true };
		case 'account':
			return e.value.accountId === ctx.owner ? { me: true } : {};
		case 'content':
			return e.value.kind === 'group' ? { groups: true } : {};
		case 'contentRefresh':
			// VRChat's content-refresh for the account's favorites, should it send one.
			return e.value.accountId === ctx.owner && e.value.contentType.toLowerCase().includes('favorite') ? { favorites: true } : {};
		default:
			return {};
	}
}

/**
 * Whether a live event can have added to the account's game log: a visit read from a game log (not
 * friends moving, which the pipeline reports for every friend), or a game log batch of this account.
 */
export function gameLogEventMatters(event: ServerEvent, owner: string | undefined): boolean {
	const e = event.event;
	if (e.case === 'visit') return e.value.source === 'game_log' && (!e.value.accountId || e.value.accountId === owner);
	if (e.case === 'gameLog') return !!owner && e.value.accountId === owner;
	return false;
}

// Name and trust history can belong to former friends too.
export function friendLogEventMatters(event: ServerEvent, owner: string): boolean {
	const e = event.event;
	if (e.case === 'friendship') return e.value.ownerUserId === owner;
	return e.case === 'user' && e.value.changed.some((field) => field === 'display_name' || field === 'trust');
}
