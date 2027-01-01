import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
import { SvelteMap } from 'svelte/reactivity';
import { accountPath, api } from '#lib/api/client.js';
import type { Instance } from '#lib/api/types.js';
import { isRealInstance, parseLocation, type ParsedLocation } from '#lib/instances/location.js';
import { vrchatAuth, ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { desktop } from '#lib/agent/desktop.svelte.js';
import { m } from '#lib/paraglide/messages.js';
import { copyText } from '#lib/helpers/feedback.js';
import { createInstanceBody, DEFAULT_INSTANCE_CHOICES, quickInstanceChoices, REGIONS, usableCategories, usableVibes, type InstanceCategory, type InstanceChoices, type InstanceVibe } from '#lib/instances/instance-create.js';

export { REGIONS, type InstanceChoices };

// The original's getLaunchURL, buildLegacyInstanceTag and launch store, for a web client: launching
// goes through the vrchat:// link, which VRChat's own launcher handles on this machine.

/** Instances known to be closed, with when: what the original reads from its cachedInstances' closedAt. */
export const closedInstances = new SvelteMap<string, string>();

/**
 * Who VRChat says owns an instance, for public instances whose tag names no creator (upstream
 * 24fd42c2's cachedInstances ownerId fallback). Group owners are left out.
 */
export const instanceOwners = new SvelteMap<string, string>();

/**
 * The category and vibes a live fetch of an instance reported: what the original's InstanceCategory
 * reads from its cachedInstances, so the icon beside a location never fetches on its own (upstream 27e9acf9).
 */
export const instanceTags = new SvelteMap<string, { categoryId: string; vibeIds: string[] }>();

/** The instance's creator: the tag's user, else the owner a fetch of the instance reported. */
export function instanceCreator(location: string, tagUserId?: string | null): string | undefined {
	return tagUserId || instanceOwners.get(location) || undefined;
}

/** Remembers an instance's closed state from any fetch of it, and returns it unchanged. */
export function noteInstance<T extends Pick<Instance, 'location' | 'closedAt'> | undefined>(instance: T): T {
	if (instance?.closedAt) closedInstances.set(instance.location, instance.closedAt);
	return instance;
}

/** Fetches an instance only to learn whether it has closed. */
export function checkClosed(location: string): void {
	if (!parseLocation(location).instanceId || closedInstances.has(location)) return;
	api.get<Instance>(`/1/instances/${encodeURIComponent(location)}`).then(noteInstance, () => {});
}

export type ShortNames = { shortName?: string | null; secureName?: string | null };

export function launchUrl(L: Pick<ParsedLocation, 'worldId' | 'instanceId'> & { shortName?: string }): string {
	const world = `https://vrchat.com/home/launch?worldId=${encodeURIComponent(L.worldId)}`;
	if (!L.instanceId) return world;
	const instance = `${world}&instanceId=${encodeURIComponent(L.instanceId)}`;
	return L.shortName ? `${instance}&shortName=${encodeURIComponent(L.shortName)}` : instance;
}

export function buildLegacyInstanceTag(options: {
	instanceName: string;
	userId: string;
	accessType: string;
	groupId?: string;
	groupAccessType?: string;
	region: string;
	ageGate?: boolean;
	strict?: boolean;
}): string {
	const { instanceName, userId, accessType, groupId, groupAccessType, region, ageGate, strict } = options;
	const tags: string[] = [];
	if (instanceName) tags.push(instanceName);
	if (accessType !== 'public') {
		if (accessType === 'friends+') tags.push(`~hidden(${userId})`);
		else if (accessType === 'friends') tags.push(`~friends(${userId})`);
		else if (accessType === 'group') {
			tags.push(`~group(${groupId})`);
			tags.push(`~groupAccessType(${groupAccessType})`);
		} else tags.push(`~private(${userId})`);
		if (accessType === 'invite+') tags.push('~canRequestInvite');
	}
	if (accessType === 'group' && ageGate) tags.push('~ageGate');
	const code = REGIONS.find((r) => r.value === region)?.code;
	if (code) tags.push(`~region(${code})`);
	if (strict && (accessType === 'invite' || accessType === 'friends')) tags.push('~strict');
	return tags.join('');
}

/** The original's canOpenInstanceInGame. */
export const canOpenInGame = (): boolean => desktop.connected && desktop.gameRunning;

/**
 * The original's launchGame, on the desktop app's PC, in the profile chosen in the launch options.
 * Throws Desktop.GameRunning unless a second copy is asked for.
 */
export async function launchGame(location: string, shortName: string | null | undefined, options: { desktopMode: boolean; allowSecondInstance: boolean }): Promise<void> {
	const profile = loadLaunchProfile(vrchatAuth.ownerUserId);
	const path = ownPath('/game/launch');
	const url = await gameLaunchLink(location, shortName);
	await api.post(path, { url, ...options, profile });
}

// The original's isOpeningInstance: a second click while one is opening, or within a second of it,
// is ignored, since two quick opens hang VRChat (upstream issue 1384).
const opening = $state({ now: false });

/** An instance is being opened in the game, or was within the last second: the original's isOpeningInstance. */
export const isOpeningInstance = (): boolean => opening.now;

/** The original's tryOpenInstanceInVrc: falls back to a self invite. Returns which of the two happened, or 'ignored' during the guard. */
export async function openInGame(location: string, shortName?: string | null): Promise<'opened' | 'invited' | 'ignored'> {
	if (opening.now) return 'ignored';
	opening.now = true;
	try {
		const url = await gameLaunchLink(location, shortName);
		await api.post(ownPath('/game/open'), { url });
		return 'opened';
	} catch {
		await selfInvite(location, shortName);
		return 'invited';
	} finally {
		setTimeout(() => (opening.now = false), 1000);
	}
}

/** Open it in the running game when that can be done, else send the self invite. Returns what to tell the user. */
export async function joinInstance(location: string, shortName?: string | null): Promise<string> {
	if (!canOpenInGame()) {
		await selfInvite(location, shortName);
		return m.message_invite_self_sent();
	}
	const result = await openInGame(location, shortName);
	if (result === 'ignored') return '';
	return result === 'opened' ? m.message_instance_opened_in_game() : m.message_instance_open_failed_self_invite();
}

const LAUNCH_MODE_KEY = 'vrcx.launchAsDesktop';

export const loadLaunchAsDesktop = (): boolean => readSetting<boolean>(LAUNCH_MODE_KEY, false) === true;
export const saveLaunchAsDesktop = (value: boolean): void => storeSetting(LAUNCH_MODE_KEY, value);

/** The highest profile the server takes; VRChat names no limit of its own. */
export const MAX_LAUNCH_PROFILE = 2147483647;

// Kept per account: a VRChat profile holds a login of its own, so another account's launch belongs in another one.
const launchProfileKey = (account: string) => `vrcx.launchProfile.${account}`;

const isLaunchProfile = (value: unknown): value is number => Number.isInteger(value) && (value as number) >= 0 && (value as number) <= MAX_LAUNCH_PROFILE;

/**
 * What is typed in the launch options' profile field (upstream PR 1986): a profile number, null for
 * an emptied field (the PC's own launch arguments decide), or undefined for anything else.
 */
export function parseLaunchProfile(text: string): number | null | undefined {
	const typed = text.trim();
	if (!typed) return null;
	const value = /^\d+$/.test(typed) ? Number(typed) : undefined;
	return isLaunchProfile(value) ? value : undefined;
}

/** The profile this account's launches start VRChat in, or null to leave it to the PC's launch arguments. */
export function loadLaunchProfile(account: string): number | null {
	const stored = account ? readSetting<unknown>(launchProfileKey(account), null) : null;
	return isLaunchProfile(stored) ? stored : null;
}

export function saveLaunchProfile(account: string, profile: number | null): void {
	if (account) storeSetting(launchProfileKey(account), profile);
}

export function getShortNames(location: string): Promise<ShortNames> {
	return api.get<ShortNames>(ownPath('/instances/short-name'), { location });
}

/**
 * The New Instance dialog's Copy, as the original's copyInstanceUrl: looks the short name up again
 * and copies the launch url through copyText, which says "copied" or "Copy failed" itself. A short
 * name that cannot be looked up leaves the url without one. Returns the short name for the dialog
 * to keep, and whether the copy went through so the dialog can show the failure too.
 */
export async function copyNewInstanceUrl(location: string): Promise<{ shortName: string; copied: boolean }> {
	const L = parseLocation(location);
	const names = await getShortNames(location).catch((): ShortNames => ({}));
	const shortName = names.shortName ?? '';
	const copied = await copyText(launchUrl({ worldId: L.worldId, instanceId: L.instanceId, shortName }));
	return { shortName, copied };
}

export function selfInvite(location: string, shortName?: string | null): Promise<unknown> {
	return api.post(ownPath('/instances/self-invite'), { location, shortName: shortName || null });
}

/** The original's getLaunchUrl: a closed instance needs a short or secure name, and a public one may have none. */
export async function gameLaunchLink(location: string, shortName?: string | null): Promise<string> {
	const L = parseLocation(location);
	if (shortName && L.accessType !== 'public' && L.groupAccessType !== 'public') return vrchatLaunchUrl(location, shortName);
	const names = await getShortNames(location).catch((): ShortNames => ({}));
	return vrchatLaunchUrl(location, names.shortName || names.secureName);
}

/** The vrchat://launch link VRChat's launcher opens, as the original's getLaunchUrl writes it: the tag and names unescaped. */
export function vrchatLaunchUrl(location: string, shortName?: string | null): string {
	const url = `vrchat://launch?ref=vrcx.app&id=${location}`;
	return shortName ? `${url}&shortName=${shortName}` : url;
}

/** The original's checkCanInviteSelf. */
export function canInviteSelf(location: string, ownUserId: string, friendIds?: ReadonlySet<string>): boolean {
	if (!location || closedInstances.has(location)) return false;
	const L = parseLocation(location);
	if (L.userId === ownUserId) return true;
	return !(L.accessType === 'friends' && friendIds && !friendIds.has(L.userId ?? ''));
}

/**
 * What the original's InstanceActionBar shows for an instance. Launch and the button beside it
 * come together, and only where checkCanInviteSelf holds: not for a closed instance, nor for a
 * friends instance of someone who is no friend. The second button opens the instance in the
 * running game where that can be done and is a self invite otherwise; while an instance is
 * opening it is a spinner that cannot be clicked.
 */
export function instanceActionBar(location: string, ownUserId: string, friendIds?: ReadonlySet<string>): { visible: boolean; opensInGame: boolean; opening: boolean } {
	const opensInGame = canOpenInGame();
	return { visible: isRealInstance(location) && canInviteSelf(location, ownUserId, friendIds), opensInGame, opening: opensInGame && isOpeningInstance() };
}

export type CreatedInstance = { location: string; instanceId: string; shortName?: string | null; secureName?: string | null };

const CHOICES_KEY = 'vrcx.newInstance';

/** The New Instance choices, remembered between visits as the original's config keys remember them. */
export function loadInstanceChoices(): InstanceChoices {
	return { ...DEFAULT_INSTANCE_CHOICES, ...readSetting<Partial<InstanceChoices>>(CHOICES_KEY, {}) };
}

export function saveInstanceChoices(choices: InstanceChoices, ownUserId: string): void {
	storeSetting(CHOICES_KEY, { ...choices, legacyUserId: choices.legacyUserId === ownUserId ? '' : choices.legacyUserId });
}

/** The original's createNewInstance. */
export function createInstance(worldId: string, choices: InstanceChoices, extra: { roleIds?: string[]; canAgeGate?: boolean } = {}): Promise<CreatedInstance> {
	return api.post<CreatedInstance>(ownPath('/instances'), createInstanceBody(worldId, choices, extra));
}

/** The world menu's New Instance and Self Invite: the remembered choices, without the dialog. */
export async function createAndSelfInvite(worldId: string): Promise<string> {
	const created = await createInstance(worldId, quickInstanceChoices(loadInstanceChoices()));
	return joinInstance(created.location, created.shortName);
}

/** The original's checkCanInvite. */
export function canInvite(location: string, ownUserId: string, currentLocation?: string | null): boolean {
	if (!location || closedInstances.has(location)) return false;
	const L = parseLocation(location);
	if (L.accessType === 'public' || L.accessType === 'group' || L.userId === ownUserId) return true;
	if (L.accessType === 'invite' || L.accessType === 'friends') return false;
	return currentLocation === location;
}

/** The original's instanceCategories and instanceVibes: VRChat's lists, loaded once per sign-in. */
export const instanceCatalog = $state<{ categories: InstanceCategory[]; vibes: InstanceVibe[] }>({ categories: [], vibes: [] });
let catalogFor = '';
let catalogLoading: Promise<void> | undefined;

/**
 * The original's loadInstanceCategoriesAndVibes: both lists in one instanceOptions fetch (upstream
 * fd9fff94), tried again until both have loaded.
 */
export function loadInstanceCategoriesAndVibes(): Promise<void> {
	const owner = vrchatAuth.ownerUserId;
	if (!owner) return Promise.resolve();
	if (catalogFor !== owner) {
		catalogFor = owner;
		catalogLoading = undefined;
		instanceCatalog.categories = [];
		instanceCatalog.vibes = [];
	}
	if (instanceCatalog.categories.length > 0 && instanceCatalog.vibes.length > 0) return Promise.resolve();
	// The layout asks at sign-in while the sidebar's instance tooltips ask too: one read for all of them.
	if (catalogLoading) return catalogLoading;
	const loading: Promise<void> = (async () => {
		try {
			const catalog = await api.get<{ categories?: InstanceCategory[]; vibes?: InstanceVibe[] }>(accountPath(owner, '/instances/catalog'));
			if (catalogFor !== owner) return;
			instanceCatalog.categories = usableCategories(catalog?.categories);
			instanceCatalog.vibes = usableVibes(catalog?.vibes);
		} catch {
			// Tried again the next time a list is needed.
		}
	})().finally(() => {
		if (catalogLoading === loading) catalogLoading = undefined;
	});
	catalogLoading = loading;
	return loading;
}

export const instanceDialogs = $state<{
	newInstance?: { worldId: string };
	launch?: { location: string; shortName?: string | null };
	invite?: { location: string };
}>({});
