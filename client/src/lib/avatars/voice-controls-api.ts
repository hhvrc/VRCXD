import { accountPath, api } from '#lib/api/client.js';
import type { OwnAvatar } from '#lib/api/types.js';

// Every request of the avatar control editor and the shapes it reads, so a change of the server's
// paths or fields is made here only. The original has no counterpart.

export type ControlKind = 'bool' | 'int' | 'float';
export type ControlValue = boolean | number;

/** One parameter of the avatar worn now, as the PC's agent reads it from VRChat. */
export type LiveControl = {
	/** What follows `/avatar/parameters/` in its OSC address. */
	key: string;
	label: string;
	menu?: string | null;
	kind: ControlKind;
	aliases?: string[] | null;
	/** The parameter's own value; `inverted` says that false is the state a person calls on. */
	value: ControlValue;
	inverted?: boolean | null;
};

export type ControlDiagnostic = { at: string; stage: string; message: string };

export type ControlSnapshot = {
	avatarId?: string | null;
	controls?: LiveControl[] | null;
	diagnostics?: ControlDiagnostic[] | null;
};

/** What the account changed about a control. `inverted` null leaves it to the agent. */
export type ControlEdit = { avatarId: string; key: string; aliases: string[]; inverted: boolean | null; links: string[] };

export type VoicePreset = { avatarId: string; values: Record<string, ControlValue> };

/**
 * The account's voice profile. It is saved whole, so what this page does not edit (avatar names,
 * learned matches and any field a newer server adds) goes back as it came.
 */
export type VoiceProfile = {
	revision: number;
	avatars: Record<string, string>;
	presets: Record<string, VoicePreset>;
	phrases: Record<string, string>;
	preferences?: Record<string, Record<string, number>>;
	matches?: unknown[];
	controls?: ControlEdit[];
};

export const readControls = (account: string) => api.get<ControlSnapshot>(accountPath(account, '/voice-controls'));

export const sendControls = (account: string, avatarId: string, values: Record<string, ControlValue>) =>
	api.post<unknown>(accountPath(account, '/voice-controls'), { avatarId, values });

export const readVoiceProfile = (account: string) => api.get<VoiceProfile>(accountPath(account, '/voice-profile'), { includeMatches: true, includeControls: true });

export const saveVoiceProfile = (account: string, profile: VoiceProfile) =>
	api.post<VoiceProfile>(accountPath(account, '/voice-profile'), profile);

/** The account's own avatars as the server has them stored, for the worn avatar's name and picture. */
export const readOwnAvatars = (account: string) => api.get<OwnAvatar[]>(accountPath(account, '/avatars'));
