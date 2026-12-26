import { accountPath, api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

// The account's PC as its agent reports it (GET /1/accounts/{id}/desktop): whether the agent is
// connected, the game and SteamVR on that PC, and what the agent can do there. The original read
// all of this from its own process; here it is the PC the agent runs on.

/** The ClientAction families an agent declares, as the server names them. */
export type AgentCapability =
	| 'launch'
	| 'open_instance'
	| 'screenshots'
	| 'photo_library'
	| 'ipc'
	| 'ipc_listening'
	| 'ipc_waiting'
	| 'folders'
	| 'pick_path'
	| 'vrchat_config'
	| 'registry'
	| 'local_moderations'
	| 'cache'
	| 'save_media'
	| 'notifications'
	| 'discord'
	| 'calendar'
	| 'settings'
	| 'openvr'
	| 'chime'
	| 'speech'
	| 'tray';

export type AgentFolders = { appData: string; photos: string; screenshots: string; cache: string; ugcPhotos: string; crashDumps: string };

export type DesktopState = {
	connected: boolean;
	gameRunning: boolean;
	clientName: string;
	/** The game session times of the account's PC (the original's $online_for and last session). */
	gameStartedAt: string | null;
	lastGameStartedAt: string | null;
	lastGameStoppedAt: string | null;
	/** VRChat last started in desktop mode on that PC (the original's isGameNoVR). */
	gameNoVr: boolean;
	/** SteamVR runs on that PC (the original's isSteamVRRunning). */
	steamVrRunning: boolean;
	/** Nobody wears the headset (the agent's OpenVR, the original's isHmdAfk). */
	hmdAfk: boolean;
	/**
	 * What the running VRChat on that PC, or else the one that ran there last, was started with, as the
	 * agent read it from the game's process (the original's GetVRChatLaunchArguments); empty when not known.
	 */
	lastLaunchArguments: string;
	/** What that PC's agent does (see AgentCapability); an older agent declares nothing. */
	capabilities: AgentCapability[];
	os: string | null;
	/** Where VRChat keeps its files on that PC. */
	folders: AgentFolders | null;
};

/** GET desktop as the server sends it: an older server leaves fields out. */
export type DesktopStatus = { connected: boolean; gameRunning: boolean } & { [K in Exclude<keyof DesktopState, 'connected' | 'gameRunning' | 'capabilities'>]?: DesktopState[K] | null } & { capabilities?: string[] };

const NO_DESKTOP: DesktopState = {
	connected: false,
	gameRunning: false,
	clientName: '',
	gameStartedAt: null,
	lastGameStartedAt: null,
	lastGameStoppedAt: null,
	gameNoVr: false,
	steamVrRunning: false,
	hmdAfk: false,
	lastLaunchArguments: '',
	capabilities: [],
	os: null,
	folders: null
};

/** The status as the page keeps it: what the server left out or sent as null is the default. */
export function desktopFrom(status: DesktopStatus): DesktopState {
	const state: Record<string, unknown> = { ...NO_DESKTOP };
	for (const [key, value] of Object.entries(status)) if (key in NO_DESKTOP && value != null) state[key] = value;
	return state as DesktopState;
}

/** The desktop app the game runs next to: the page reaches VRChat through it. */
export const desktop = $state<DesktopState>({ ...NO_DESKTOP });

/** Whether the account's PC is connected and its agent does this. */
export const agentCan = (capability: AgentCapability): boolean => desktop.connected && desktop.capabilities.includes(capability);

let active: { again: boolean; done: Promise<void> } | undefined;
let shownFor: string | undefined;

export function clearDesktop() {
	active = undefined;
	shownFor = undefined;
	Object.assign(desktop, NO_DESKTOP);
}

export async function refreshDesktop(): Promise<void> {
	const owner = vrchatAuth.ownerUserId;
	if (!owner || shownFor !== owner) clearDesktop();
	if (!owner) return;
	shownFor = owner;
	if (active) {
		active.again = true;
		return active.done;
	}

	// Events during a read can describe a newer PC. Share one trailing read and
	// invalidate the whole chain on disconnect, even for the same owner.
	const request = { again: false, done: Promise.resolve() };
	active = request;
	request.done = (async () => {
		do {
			request.again = false;
			let next: DesktopState;
			try {
				next = desktopFrom(await api.get<DesktopStatus>(accountPath(owner, '/desktop')));
			} catch {
				next = NO_DESKTOP;
			}
			if (active !== request) return;
			if (vrchatAuth.ownerUserId !== owner) return clearDesktop();
			if (!request.again) Object.assign(desktop, next);
		} while (request.again);
		active = undefined;
	})();
	return request.done;
}
