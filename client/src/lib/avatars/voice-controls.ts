import type { ControlEdit, ControlKind, ControlValue, LiveControl, VoicePreset, VoiceProfile } from './voice-controls-api.js';

// The rules of the avatar control editor, without requests or state.

/** What the server takes (VoiceProfiles.Valid). */
export const NAME_MAX = 64;
export const PRESET_MAX = 64;
export const ALIAS_MAX = 32;

const FLOAT_TOLERANCE = 0.01;

const hasControlCharacter = (text: string) => /\p{Cc}/u.test(text);
export const validName = (name: string) => !!name.trim() && name.length <= NAME_MAX && !hasControlCharacter(name);
const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

export const editFor = (profile: VoiceProfile | null, avatarId: string, key: string): ControlEdit | undefined =>
	profile?.controls?.find((c) => c.avatarId === avatarId && c.key === key);

/** The names a control answers to besides its label: the account's, then those the agent made from the parameter's name. */
export const aliasesOf = (profile: VoiceProfile | null, avatarId: string, control: LiveControl): string[] =>
	[...(editFor(profile, avatarId, control.key)?.aliases ?? []), ...(control.aliases ?? [])].filter((name, at, all) => all.findIndex((other) => sameName(other, name)) === at);

/** Whether false is the state a person calls on: the account's choice, else what the agent found. */
export const isInverted = (control: LiveControl, edit?: ControlEdit): boolean => control.kind === 'bool' && (edit?.inverted ?? control.inverted ?? false);

/** Turns a bool between the parameter's value and what the switch shows; the same both ways. */
export const flip = (value: ControlValue, inverted: boolean): boolean => (value === true) !== inverted;

export function sameValue(a: ControlValue | undefined, b: ControlValue | undefined): boolean {
	return typeof a === 'number' && typeof b === 'number' ? Math.abs(a - b) < FLOAT_TOLERANCE : a === b;
}

/**
 * What one change is expected to do, shown until it is read back: the control's own value, and for a
 * bool the same parameter value on every linked bool the avatar has. Links are followed one step, as
 * the agent follows them; it is the one that sets them, so only the control itself is sent.
 */
export function expectedValues(controls: LiveControl[], profile: VoiceProfile | null, avatarId: string, key: string, value: ControlValue): Record<string, ControlValue> {
	const values: Record<string, ControlValue> = { [key]: value };
	if (typeof value !== 'boolean') return values;
	for (const link of editFor(profile, avatarId, key)?.links ?? []) {
		if (controls.some((c) => c.key === link && c.kind === 'bool')) values[link] = value;
	}
	return values;
}

/** Whether the value can be sent back: an animator can hold one outside what a parameter is set to. */
export const settable = ({ kind, value }: LiveControl): boolean =>
	kind === 'bool' || (kind === 'int' ? Number(value) >= 0 && Number(value) <= 255 : Math.abs(Number(value)) <= 1);

export type ControlGroup = { menu: string; controls: LiveControl[] };

/** The controls a search and kind leave, by the avatar menu they are in; those in none come last. */
export function groupControls(controls: LiveControl[], profile: VoiceProfile | null, avatarId: string, search = '', kind: ControlKind | 'all' = 'all'): ControlGroup[] {
	const words = search.toLowerCase().split(/\s+/).filter(Boolean);
	const groups = new Map<string, LiveControl[]>();
	for (const control of controls) {
		if (kind !== 'all' && control.kind !== kind) continue;
		const menu = control.menu?.trim() ?? '';
		const text = [control.label, control.key, menu, ...aliasesOf(profile, avatarId, control)].join('\n').toLowerCase();
		if (!words.every((word) => text.includes(word))) continue;
		groups.set(menu, [...(groups.get(menu) ?? []), control]);
	}
	const byName = (a: string, b: string) => a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' });
	return [...groups]
		.map(([menu, found]) => ({ menu, controls: found.sort((a, b) => byName(a.label, b.label) || byName(a.key, b.key)) }))
		.sort((a, b) => Number(!a.menu) - Number(!b.menu) || byName(a.menu, b.menu));
}

/** The controls that differ from where they were when the picker started. */
export const changedKeys = (baseline: ReadonlyMap<string, ControlValue>, controls: LiveControl[]): string[] =>
	controls.filter((c) => baseline.has(c.key) && !sameValue(baseline.get(c.key), c.value)).map((c) => c.key);

/** The picked list with what changed since put first, the newest first; what changed back stays. */
export const pickedKeys = (picked: string[], changed: string[]): string[] => [...changed.filter((key) => !picked.includes(key)), ...picked];

export type AliasProblem = 'invalid' | 'taken';

/** Why the alias cannot be added to the control, if it cannot. Two controls with one name could not be told apart by voice. */
export function aliasProblem(alias: string, control: LiveControl, controls: LiveControl[], profile: VoiceProfile | null, avatarId: string): AliasProblem | null {
	if (!validName(alias)) return 'invalid';
	const taken = controls.some((other) => other.key !== control.key && [other.label, ...aliasesOf(profile, avatarId, other)].some((name) => sameName(name, alias)));
	return taken ? 'taken' : null;
}

/** Adds what is typed, split at commas, leaving out what the list has. */
export function addAliases(aliases: string[], typed: string): string[] {
	const next = [...aliases];
	for (const name of typed.split(',').map((part) => part.trim().replace(/\s+/g, ' '))) {
		if (name && !next.some((other) => sameName(other, name))) next.push(name);
	}
	return next;
}

/** The profile with this control's edit in place of the one before; an edit that says nothing is dropped. */
export function withEdit(profile: VoiceProfile, edit: ControlEdit): VoiceProfile {
	const others = (profile.controls ?? []).filter((c) => c.avatarId !== edit.avatarId || c.key !== edit.key);
	const empty = !edit.aliases.length && edit.inverted === null && !edit.links.length;
	return { ...profile, controls: empty ? others : [...others, edit] };
}

export type PresetProblem = 'invalid' | 'taken' | 'empty' | 'tooMany';

export function presetProblem(name: string, count: number, profile: VoiceProfile | null, replacing?: string): PresetProblem | null {
	if (!validName(name)) return 'invalid';
	if (Object.keys(profile?.presets ?? {}).some((other) => other !== replacing && sameName(other, name))) return 'taken';
	return count === 0 ? 'empty' : count > PRESET_MAX ? 'tooMany' : null;
}

export const withPreset = (profile: VoiceProfile, name: string, preset: VoicePreset): VoiceProfile => ({ ...profile, presets: { ...profile.presets, [name]: preset } });

/** Also drops the phrases and learned preferences that name the preset: the server refuses a phrase for a command that is gone. */
export function withoutPreset(profile: VoiceProfile, name: string): VoiceProfile {
	const { [name]: _, ...presets } = profile.presets;
	const commands = [`load ${name}`, `save as ${name}`];
	const phrases = Object.fromEntries(Object.entries(profile.phrases).filter(([, target]) => !commands.some((command) => sameName(command, target))));
	const next: VoiceProfile = { ...profile, presets, phrases };
	if (profile.preferences) {
		next.preferences = Object.fromEntries(
			Object.entries(profile.preferences).map(([mood, choices]) => [mood, Object.fromEntries(Object.entries(choices).filter(([key]) => key !== `preset:${name}`))])
		);
	}
	return next;
}

export type AvatarPreset = { name: string; values: Record<string, ControlValue>; missing: string[]; active: boolean };

/** The presets of this avatar, with the parameters it no longer has and whether it looks like that now. */
export function presetsFor(profile: VoiceProfile | null, avatarId: string, controls: LiveControl[]): AvatarPreset[] {
	const now = new Map(controls.map((c) => [c.key, c.value]));
	return Object.entries(profile?.presets ?? {})
		.filter(([, preset]) => preset.avatarId === avatarId)
		.map(([name, { values }]) => ({
			name,
			values,
			missing: Object.keys(values).filter((key) => !now.has(key)),
			active: Object.entries(values).every(([key, value]) => sameValue(now.get(key), value))
		}))
		.sort((a, b) => a.name.localeCompare(b.name));
}

/** A control's value in words: a switch's as a person sees it, a slider's in percent. */
export function valueText(control: LiveControl, value: ControlValue, inverted: boolean, on: string, off: string): string {
	if (control.kind === 'bool') return flip(value, inverted) ? on : off;
	return control.kind === 'float' ? `${Math.round(Number(value) * 100)}%` : String(value);
}
