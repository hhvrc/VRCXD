import { ApiError } from '#lib/api/client.js';
import type { OwnAvatar } from '#lib/api/types.js';
import { Latest } from '#lib/helpers/latest.js';
import { m } from '#lib/paraglide/messages.js';
import {
	readControls, readOwnAvatars, readVoiceProfile, saveVoiceProfile, sendControls,
	type ControlEdit, type ControlSnapshot, type ControlValue, type LiveControl, type VoicePreset, type VoiceProfile
} from './voice-controls-api.js';
import { changedKeys, expectedValues, pickedKeys, presetProblem, sameValue, withEdit, withoutPreset, withPreset } from './voice-controls.js';

const READ_EVERY = 2000;
/** While the person looks for a control by using it in the game, or a change is on its way. */
const PICK_EVERY = 750;
const SAVE_ATTEMPTS = 3;
/** The server keeps a change 5 seconds for the PC, which then checks for 2 that the game took it. */
const SHOWN_WITHIN = 9000;

type Change = { avatarId: string; expected: [string, ControlValue][] };

/**
 * The live controls of the avatar one account wears and what the account's voice profile says
 * about them. Made for one account and one visit of the page: `start` reads, `stop` ends it.
 */
export class VoiceControls {
	readonly #owner: string;
	readonly #latest = new Latest();
	#timer: ReturnType<typeof setTimeout> | undefined;
	#stopped = true;
	#sending: Promise<unknown> = Promise.resolve();
	/** What to run on every new snapshot: the changes still waiting to show. */
	readonly #waiting = new Set<() => void>();
	#baseline = new Map<string, ControlValue>();
	#avatars: OwnAvatar[] | undefined;

	#snapshot = $state.raw<ControlSnapshot | null>(null);
	/** Values sent and not read back yet, so a switch does not jump back while the game takes them. */
	#pending = $state.raw<ReadonlyMap<string, { value: ControlValue; change: Change }>>(new Map());

	profile = $state.raw<VoiceProfile | null>(null);
	/** Why the last read failed; the controls shown are then not live. */
	error = $state('');
	profileError = $state('');
	loading = $state(true);
	saving = $state(false);
	applying = $state(0);
	picking = $state(false);
	picked = $state.raw<string[]>([]);
	/** The worn avatar in the account's own list; one by somebody else is not in it. */
	avatar = $state.raw<OwnAvatar['avatar'] | undefined>();

	readonly avatarId = $derived(this.#snapshot?.avatarId ?? '');
	readonly controls = $derived.by((): LiveControl[] =>
		(this.#snapshot?.controls ?? []).map((c) => (this.#pending.has(c.key) ? { ...c, value: this.#pending.get(c.key)!.value } : c))
	);
	readonly diagnostics = $derived((this.#snapshot?.diagnostics ?? []).toSorted((a, b) => Date.parse(b.at) - Date.parse(a.at)));
	readonly live = $derived(!this.error && !!this.avatarId);

	constructor(owner: string) {
		this.#owner = owner;
	}

	start(): void {
		this.#stopped = false;
		void this.loadProfile();
		void this.#poll();
	}

	stop(): void {
		this.#stopped = true;
		this.#latest.cancel();
		clearTimeout(this.#timer);
		for (const look of [...this.#waiting]) look();
	}

	async #poll(): Promise<void> {
		clearTimeout(this.#timer);
		// A page in the background asks the PC for nothing.
		if (this.applying || typeof document === 'undefined' || !document.hidden) await this.refresh();
		if (this.#stopped) return;
		clearTimeout(this.#timer);
		this.#timer = setTimeout(() => void this.#poll(), this.picking || this.applying ? PICK_EVERY : READ_EVERY);
	}

	async refresh(): Promise<void> {
		const current = this.#latest.start();
		try {
			const snapshot = await readControls(this.#owner);
			if (current()) this.#take(snapshot);
		} catch (err) {
			if (current()) this.error = ApiError.from(err).message;
		} finally {
			if (current()) this.loading = false;
		}
	}

	#take(snapshot: ControlSnapshot): void {
		const changedAvatar = (snapshot.avatarId ?? '') !== this.avatarId;
		this.#snapshot = snapshot;
		this.error = '';
		for (const look of [...this.#waiting]) look();
		if (changedAvatar) {
			this.#pending = new Map();
			this.stopPicking();
			void this.#findAvatar();
		} else if (this.picking) {
			// A control that appeared since is compared from its first value on.
			for (const control of this.controls) if (!this.#baseline.has(control.key)) this.#baseline.set(control.key, control.value);
			this.picked = pickedKeys(this.picked, changedKeys(this.#baseline, this.controls));
		}
	}

	async #findAvatar(): Promise<void> {
		const id = this.avatarId;
		this.avatar = undefined;
		if (!id) return;
		try {
			this.#avatars ??= await readOwnAvatars(this.#owner);
		} catch (err) {
			// Only the name is missing: the page shows the avatar's id instead.
			console.warn('Could not read the avatar list', err);
		}
		if (this.avatarId === id) this.avatar = this.#avatars?.find((a) => a.avatar.id === id)?.avatar;
	}

	async loadProfile(): Promise<void> {
		this.profileError = '';
		try {
			this.profile = await readVoiceProfile(this.#owner);
		} catch (err) {
			this.profileError = ApiError.from(err).message;
		}
	}

	/** Sets a control to a value of the parameter itself (not flipped). The agent sets the bools linked to it. */
	set(key: string, value: ControlValue): Promise<void> {
		return this.apply({ [key]: value }, expectedValues(this.controls, this.profile, this.avatarId, key, value));
	}

	/**
	 * Sends values to the avatar worn now. The server only passes them on, so this resolves once the
	 * PC reads `expected` back from the game, and rejects when it does not in time.
	 */
	async apply(values: Record<string, ControlValue>, expected = values): Promise<void> {
		const avatarId = this.avatarId;
		const change: Change = { avatarId, expected: Object.entries(expected) };
		this.#pending = new Map([...this.#pending, ...change.expected.map(([key, value]) => [key, { value, change }] as const)]);
		// What this page changes is not what the person changed in the game.
		for (const [key, value] of change.expected) if (this.#baseline.has(key)) this.#baseline.set(key, value);
		this.applying++;
		try {
			// One after the other, whether or not the one before failed, so of two quick clicks the later one arrives last.
			const send = () => sendControls(this.#owner, avatarId, values);
			this.#sending = this.#sending.then(send, send);
			await this.#sending;
			await this.#shown(change);
		} catch (err) {
			// Still at its old value, which the picker must not take for a change made in the game.
			for (const [key] of change.expected) this.#baseline.delete(key);
			throw err;
		} finally {
			this.applying--;
			this.#pending = new Map([...this.#pending].filter(([, value]) => value.change !== change));
		}
	}

	/** Waits until a snapshot shows the change, or a newer change took its place. */
	#shown(change: Change): Promise<void> {
		if (this.#stopped) return Promise.resolve();
		return new Promise((resolve, reject) => {
			const end = (settle: () => void) => {
				clearTimeout(timer);
				this.#waiting.delete(look);
				settle();
			};
			const look = () => {
				if (this.#stopped) end(resolve);
				else if (this.avatarId !== change.avatarId) end(() => reject(new Error(m.avatar_controls_avatar_changed())));
				else {
					const now = new Map(this.#snapshot?.controls?.map((c) => [c.key, c.value]));
					if (change.expected.every(([key, value]) => this.#pending.get(key)?.change !== change || sameValue(now.get(key), value))) end(resolve);
				}
			};
			const timer = setTimeout(() => end(() => reject(new Error(m.avatar_controls_not_taken()))), SHOWN_WITHIN);
			this.#waiting.add(look);
			void this.#poll();
		});
	}

	startPicking(): void {
		this.#baseline = new Map(this.controls.map((c) => [c.key, c.value]));
		this.picked = [];
		this.picking = true;
		void this.#poll();
	}

	stopPicking(): void {
		this.picking = false;
		this.picked = [];
		this.#baseline = new Map();
	}

	/**
	 * Changes the profile as it is on the server now, so what the PC learned since the page was
	 * opened stays. When something else saves in between, the change is made again on the newer one.
	 */
	async #save(change: (profile: VoiceProfile) => VoiceProfile): Promise<void> {
		this.saving = true;
		try {
			for (let attempt = 1; ; attempt++) {
				const newest = await readVoiceProfile(this.#owner);
				try {
					this.profile = await saveVoiceProfile(this.#owner, change(newest));
					break;
				} catch (err) {
					if (ApiError.from(err).status !== 409 || attempt === SAVE_ATTEMPTS) throw err;
				}
			}
		} finally {
			this.saving = false;
		}
		this.profileError = '';
		if (!this.#stopped) await this.refresh();
	}

	saveEdit(edit: ControlEdit): Promise<void> {
		return this.#save((profile) => withEdit(profile, edit));
	}

	/** Saves a preset; `replacing` is the preset of that name the person meant to overwrite. */
	savePreset(name: string, preset: VoicePreset, replacing?: string): Promise<void> {
		return this.#save((profile) => {
			// Another page may have taken the name since the dialog checked it.
			if (presetProblem(name, Object.keys(preset.values).length, profile, replacing) === 'taken') throw new Error(m.avatar_controls_preset_taken());
			return withPreset(profile, name, preset);
		});
	}

	deletePreset(name: string): Promise<void> {
		return this.#save((profile) => withoutPreset(profile, name));
	}
}
