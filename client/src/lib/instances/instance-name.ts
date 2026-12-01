// What the original's InstanceName.vue, InstanceUserList.vue and Location.vue work out before they
// draw (upstream c81158dc): the "#name" of an instance with its access type as a badge of its own,
// whether it reads as unlocked, the full text a cut-off location is titled with, and who in a user
// list wears the creator's crown.
import { m } from '#lib/paraglide/messages.js';
import { regionName, type ParsedLocation } from './location.js';

const ACCESS_NAMES: Record<string, () => string> = {
	public: m.dialog_new_instance_access_type_public,
	group: m.dialog_new_instance_access_type_group,
	'friends+': m.dialog_new_instance_access_type_friend_plus,
	friends: m.dialog_new_instance_access_type_friend,
	'invite+': m.dialog_new_instance_access_type_invite_plus,
	invite: m.dialog_new_instance_access_type_invite,
	groupPublic: m.dialog_new_instance_group_access_type_public,
	groupPlus: m.dialog_new_instance_group_access_type_plus,
	groupMembers: m.dialog_new_instance_group_access_type_members
};

/** The original's translateAccessType: group kinds read "Group Public" and the like, and an unknown kind stays as it is. */
export function translateAccessType(accessTypeName: string): string {
	const name = ACCESS_NAMES[accessTypeName];
	if (!name) return accessTypeName;
	if (accessTypeName === 'groupPublic' || accessTypeName === 'groupPlus') return `${m.dialog_new_instance_access_type_group()} ${name()}`;
	return name();
}

export type InstanceNameView = {
	/** The instance's display name when VRChat gave one, else the name in its tag; shown after "#". */
	name: string;
	/** The native title of the name, for when it is cut off. */
	title: string;
	/** The access type, which sits in an outlined badge of its own. */
	access: string;
	region: string;
	regionTitle: string;
	/** The account's own instance, or the one whose short name the world page was opened with. */
	unlocked: boolean;
	strict: boolean;
};

/** The original's InstanceName: an instance without a region in its tag is US West, as VRChat has it. */
export function instanceNameView(
	L: ParsedLocation,
	options: { displayName?: string | null; shortName?: string | null; worldDialogShortName?: string | null; currentUserId?: string | null } = {}
): InstanceNameView {
	const name = options.displayName || L.instanceName;
	const region = L.region || 'us';
	const shortName = options.shortName || L.shortName;
	return {
		name,
		title: `#${name}`,
		access: translateAccessType(L.accessTypeName),
		region,
		regionTitle: regionName(region),
		unlocked: (!!shortName && options.worldDialogShortName === shortName) || (!!L.userId && options.currentUserId === L.userId),
		strict: L.strict
	};
}

/**
 * The original's fullText in Location.vue: everything the row says, for its native title when the
 * row is too narrow to say it. The instance id is part of it only while Show Instance ID is on,
 * and the group only when the row shows one.
 */
export function locationFullText(text: string, instanceName: string, showInstanceId: boolean, groupName: string): string {
	return [text, showInstanceId && instanceName ? `· #${instanceName}` : '', groupName ? `(${groupName})` : ''].filter(Boolean).join(' ');
}

/** The original's InstanceUserList: the crown goes to the creator, and to nobody when the instance has none. */
export function isInstanceCreator(userId: string, creatorId: string | null | undefined): boolean {
	return !!creatorId && userId === creatorId;
}
