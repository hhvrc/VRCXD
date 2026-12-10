import { accountPath, api } from '#lib/api/client.js';

// VRChat's group limits from its config (constants.GROUPS), which the server reads for
// GET groups/limits. The original reads them from its cached config (upstream 0eff8ee2): Edit Group
// offers MAX_LINKS links and MAX_LANGUAGES languages, the Roles dialog stops New Role at MAX_ROLES.
// These defaults are the original's fallbacks, for a config that leaves one out or before the
// limits arrive; vrchat-limits.json holds them to the server's.
export const DEFAULT_MAX_LINKS = 3;
export const DEFAULT_MAX_LANGUAGES = 3;
export const DEFAULT_MAX_ROLES = 50;

export type GroupLimits = { maxOwned: number; maxJoined: number; maxJoinedPlus: number; maxLinks: number; maxLanguages: number; maxRoles: number };

export const DEFAULT_GROUP_LIMITS: GroupLimits = {
	maxOwned: 5,
	maxJoined: 100,
	maxJoinedPlus: 200,
	maxLinks: DEFAULT_MAX_LINKS,
	maxLanguages: DEFAULT_MAX_LANGUAGES,
	maxRoles: DEFAULT_MAX_ROLES
};

let limits: Promise<GroupLimits> | undefined;
let limitsFor = '';

/** The account's group limits, fetched once per account as the original's config is; a failed read is tried again next time. */
export function groupLimits(ownerUserId: string): Promise<GroupLimits> {
	if (!limits || limitsFor !== ownerUserId) {
		limitsFor = ownerUserId;
		const read = api.get<Partial<GroupLimits>>(accountPath(ownerUserId, '/groups/limits')).then((got) => ({ ...DEFAULT_GROUP_LIMITS, ...got }));
		limits = read;
		read.then(undefined, () => {
			if (limits === read) limits = undefined;
		});
	}
	return limits;
}
