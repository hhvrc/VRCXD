// The sound of the notification alarm: the original's notificationAlarmSound, playNotificationAlarm
// and stopNotificationAlarm (legacy/src/stores/settings/notifications.js). Whether the alarm sounds
// is decided on the server (its notification router, from the original's playNotyAlarm); this is
// only what plays when it does, and what the Settings page previews.
//
// The original keeps the path of a file on the PC and reads it through its bridge. A page cannot
// read a path, so the file is chosen in the browser and kept in that browser (IndexedDB), under
// the account it was chosen for; the account's settings only hold its name. A browser that has no
// file for the account plays the default chime, as the original does when the file fails to load.

/** The original's audioMimeTypes: the files that can be chosen, by extension. */
export const ALARM_AUDIO_TYPES: Record<string, string> = {
	'.mp3': 'audio/mpeg',
	'.wav': 'audio/wav',
	'.ogg': 'audio/ogg',
	'.oga': 'audio/ogg',
	'.opus': 'audio/ogg',
	'.flac': 'audio/flac',
	'.m4a': 'audio/mp4',
	'.mp4': 'audio/mp4',
	'.aac': 'audio/aac',
	'.webm': 'audio/webm',
	'.weba': 'audio/webm'
};

/** The largest file the original's bridge hands over: 50 MB. */
export const ALARM_SOUND_MAX_BYTES = 50 * 1024 * 1024;

/** For the file picker's `accept`. */
export const ALARM_SOUND_ACCEPT = Object.keys(ALARM_AUDIO_TYPES).join(',');

/** The audio type the original's loadAlarmAudio gives a file of this name, or null when it is not one of its types. */
export function alarmSoundType(name: string): string | null {
	const dot = name.lastIndexOf('.');
	if (dot < 0) return null;
	return ALARM_AUDIO_TYPES[name.slice(dot).toLowerCase()] ?? null;
}

/** The audio type of a file that may be the alarm sound, or null: not one of the types, empty, or over 50 MB. */
export function validateAlarmSound(file: { name: string; size: number }): string | null {
	if (!(file.size > 0) || file.size > ALARM_SOUND_MAX_BYTES) return null;
	return alarmSoundType(file.name);
}

/** The original shows the file's name without its folders; a browser's file has none, but a name from elsewhere may. */
export function alarmSoundName(name: string): string {
	return name.split(/[\\/]/).pop() ?? '';
}

/** The slider's value as a gain: 0 to 100 becomes 0 to 1, and anything else is brought into that range. */
export function alarmGain(volume: number): number {
	if (!Number.isFinite(volume)) return 1;
	return Math.min(100, Math.max(0, volume)) / 100;
}

// The agent only accepts raw mono samples. Decode in the browser so the PC never
// has to open an uploaded file or trust its name, codec or container.
export function encodeDesktopSamples(samples: Float32Array): string {
	if (!samples.length || samples.length > 60 * 16000) throw new RangeError('Invalid alarm duration');
	const bytes = new Uint8Array(samples.length * 2);
	const view = new DataView(bytes.buffer);
	for (let i = 0; i < samples.length; i++) view.setInt16(2 * i, Math.round(Math.max(-1, Math.min(1, samples[i])) * 32767), true);
	let binary = '';
	for (let i = 0; i < bytes.length; i += 8192) binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
	return btoa(binary);
}

export async function desktopAlarmPcm(blob: Blob): Promise<string> {
	const audio = await new OfflineAudioContext(1, 1, 16000).decodeAudioData(await blob.arrayBuffer());
	const context = new OfflineAudioContext(1, Math.min(audio.length, 16000 * 60), 16000);
	const source = context.createBufferSource();
	source.buffer = audio;
	source.connect(context.destination);
	source.start();
	return encodeDesktopSamples((await context.startRendering()).getChannelData(0));
}

export type StoredAlarmSound = { name: string; type: string; data: Blob };

/** Where a browser keeps the sound chosen for each account. */
export type AlarmSoundStore = {
	load(accountId: string): Promise<StoredAlarmSound | undefined>;
	save(accountId: string, sound: StoredAlarmSound): Promise<void>;
	remove(accountId: string): Promise<void>;
};

/** What the player needs of an audio element. */
export type AlarmAudio = {
	volume: number;
	currentTime: number;
	/** Plays again from the start when it ends, while the alarm repeats. */
	loop: boolean;
	onended: (() => void) | null;
	play(): Promise<void>;
	pause(): void;
	/** Lets go of what the element holds (its object URL). */
	dispose(): void;
};

/** The default chime while it plays. */
export type AlarmChime = { setVolume(gain: number): void; stop(): void };

export type AlarmDeps = {
	store: AlarmSoundStore;
	/** An audio element for the stored sound, or null where there is none to be had. */
	createAudio(sound: StoredAlarmSound): AlarmAudio | null;
	/** Starts the default chime at this gain; null where the browser has no audio. */
	playChime(gain: number, onEnded: () => void): AlarmChime | null;
	/** Told whenever the alarm starts or stops sounding, for the Preview and Stop buttons. */
	onPlaying(playing: boolean): void;
	/** Whether this tab has the focus; the page's own by default. */
	hasFocus?(): boolean;
	/** Calls `handler` when this tab gets the focus, until the function it returns is called; the window's focus event by default. */
	onFocus?(handler: () => void): () => void;
};

/**
 * The longest the alarm repeats: the original's ALARM_REPEAT_MAX_MS, which it chose because how
 * long VRChat holds a ready queue slot is not known.
 */
export const ALARM_REPEAT_MAX_MS = 60_000;
/** The pause before the default chime plays again, as the original's startAlarmChime waits. */
export const ALARM_CHIME_REPEAT_GAP_MS = 1000;

const pageHasFocus = () => typeof document === 'undefined' || document.hasFocus();
const onWindowFocus = (handler: () => void) => {
	if (typeof window === 'undefined') return () => {};
	window.addEventListener('focus', handler);
	return () => window.removeEventListener('focus', handler);
};

/**
 * Plays the alarm and keeps the chosen sound. One sound at a time: starting it again, or stopping
 * it, ends what was playing.
 */
export class AlarmPlayer {
	private audio: AlarmAudio | null = null;
	private chime: AlarmChime | null = null;
	/** Counts every start and stop, so a start that was still reading its file when the next came does not play over it. */
	private run = 0;
	/** While the alarm repeats: the timer that ends it at ALARM_REPEAT_MAX_MS. */
	private repeatCap: ReturnType<typeof setTimeout> | null = null;
	/** While the alarm repeats: stops listening for the tab's focus. */
	private stopListening: (() => void) | null = null;
	/** The gain the next repeat of the chime plays at, so the slider is heard in it. */
	private gain = 1;

	constructor(private deps: AlarmDeps) {}

	/**
	 * The original's browseNotificationAlarmSound once a file is picked: kept when it is one of
	 * the audio types and at most 50 MB, and null otherwise, with nothing changed. Whatever was
	 * playing stops.
	 */
	async choose(accountId: string, file: Blob & { name: string }): Promise<StoredAlarmSound | null> {
		const type = validateAlarmSound(file);
		if (!type) return null;
		const sound = { name: alarmSoundName(file.name), type, data: file as Blob };
		await this.deps.store.save(accountId, sound);
		this.stop();
		return sound;
	}

	/** The original's clearNotificationAlarmSound: back to the default chime. */
	async clear(accountId: string): Promise<void> {
		this.stop();
		await this.deps.store.remove(accountId);
	}

	/** Whether this browser keeps a sound for the account, and under what name. */
	async kept(accountId: string): Promise<string | null> {
		try {
			return (await this.deps.store.load(accountId))?.name ?? null;
		} catch (err) {
			console.warn('Failed to read the alarm sound kept in this browser:', err);
			return null;
		}
	}

	/**
	 * The original's playNotificationAlarm. `custom` is whether the account has a sound of its own
	 * set: then the file this browser keeps for it plays, and the default chime plays when there
	 * is none, when it cannot be read or when the browser will not play it.
	 *
	 * `repeat` is the original's playNotificationAlarm({ repeat: true }) with its Repeat Alarm
	 * switch on (the server sends it only then): when this tab does not have the focus, the file
	 * loops, or the chime plays again a second after it ends, until the tab gets the focus or a
	 * minute has passed. The original waits for its window's focus; a page can only see its own
	 * tab's. The Preview button plays once.
	 */
	async play(accountId: string, volume: number, custom: boolean, repeat = false): Promise<void> {
		this.stop();
		const run = this.run;
		const gain = alarmGain(volume);
		this.gain = gain;
		let audio: AlarmAudio | null = null;
		if (custom) {
			try {
				const sound = await this.deps.store.load(accountId);
				audio = sound ? this.deps.createAudio(sound) : null;
			} catch (err) {
				console.warn('Failed to read the alarm sound kept in this browser:', err);
			}
			// Stopped, or started again, while the file was read.
			if (run !== this.run) {
				audio?.dispose();
				return;
			}
		}
		if (repeat && !(this.deps.hasFocus ?? pageHasFocus)()) {
			const stop = () => this.stop();
			this.repeatCap = setTimeout(stop, ALARM_REPEAT_MAX_MS);
			this.stopListening = (this.deps.onFocus ?? onWindowFocus)(stop);
		}
		if (!audio) {
			this.startChime(gain);
			return;
		}
		this.audio = audio;
		audio.volume = gain;
		audio.loop = this.repeatCap !== null;
		audio.onended = () => {
			if (this.audio === audio) this.finish();
		};
		this.deps.onPlaying(true);
		try {
			await audio.play();
		} catch (err) {
			if (this.audio !== audio) return;
			console.warn('Failed to play the alarm sound, playing the default chime:', err);
			this.release();
			this.startChime(gain);
		}
	}

	/** The original's stopNotificationAlarm. */
	stop(): void {
		this.run++;
		if (this.repeatCap !== null) clearTimeout(this.repeatCap);
		this.repeatCap = null;
		this.stopListening?.();
		this.stopListening = null;
		this.chime?.stop();
		this.chime = null;
		if (this.audio) {
			this.audio.pause();
			this.audio.currentTime = 0;
		}
		this.release();
		this.deps.onPlaying(false);
	}

	/** The original's setNotificationAlarmVolume, for what is sounding now: the slider is heard as it moves. */
	setVolume(volume: number): void {
		const gain = alarmGain(volume);
		this.gain = gain;
		if (this.audio) this.audio.volume = gain;
		this.chime?.setVolume(gain);
	}

	private startChime(gain: number): void {
		const chime = this.deps.playChime(gain, () => {
			if (this.chime !== chime) return;
			if (this.repeatCap !== null) {
				// Still the alarm's chime a second later (no stop, no other alarm): play it again.
				// It stays this.chime meanwhile, so the page still shows the alarm as sounding.
				setTimeout(() => {
					if (this.chime === chime) this.startChime(this.gain);
				}, ALARM_CHIME_REPEAT_GAP_MS);
				return;
			}
			this.chime = null;
			this.deps.onPlaying(false);
		});
		this.chime = chime;
		this.deps.onPlaying(chime !== null);
	}

	private finish(): void {
		this.release();
		this.deps.onPlaying(false);
	}

	private release(): void {
		if (!this.audio) return;
		this.audio.onended = null;
		this.audio.dispose();
		this.audio = null;
	}
}

const DB = 'vrcx-alarm-sound';
const STORE = 'sounds';

function open(): Promise<IDBDatabase> {
	return new Promise((resolve, reject) => {
		const request = indexedDB.open(DB, 1);
		request.onupgradeneeded = () => request.result.createObjectStore(STORE);
		request.onsuccess = () => resolve(request.result);
		request.onerror = () => reject(request.error);
	});
}

function write(change: (store: IDBObjectStore) => void): Promise<void> {
	return open().then(
		(db) =>
			new Promise<void>((resolve, reject) => {
				const tx = db.transaction(STORE, 'readwrite');
				change(tx.objectStore(STORE));
				tx.oncomplete = () => resolve();
				tx.onerror = () => reject(tx.error);
				tx.onabort = () => reject(tx.error);
			})
	);
}

/** The browser's own store: IndexedDB, which keeps a file of this size where localStorage cannot. */
export const browserAlarmSoundStore: AlarmSoundStore = {
	async load(accountId) {
		const db = await open();
		return new Promise<StoredAlarmSound | undefined>((resolve, reject) => {
			const request = db.transaction(STORE).objectStore(STORE).get(accountId);
			request.onsuccess = () => resolve(request.result as StoredAlarmSound | undefined);
			request.onerror = () => reject(request.error);
		});
	},
	save: (accountId, sound) => write((store) => store.put(sound, accountId)),
	remove: (accountId) => write((store) => store.delete(accountId))
};

/** An audio element playing the stored file, with the type its extension gave it as the original's data URL has. */
export function browserAlarmAudio(sound: StoredAlarmSound): AlarmAudio | null {
	if (typeof Audio === 'undefined') return null;
	const url = URL.createObjectURL(new Blob([sound.data], { type: sound.type }));
	const element = new Audio(url);
	return {
		get volume() { return element.volume; },
		set volume(value) { element.volume = value; },
		get currentTime() { return element.currentTime; },
		set currentTime(value) { element.currentTime = value; },
		get loop() { return element.loop; },
		set loop(value) { element.loop = value; },
		get onended() { return element.onended as (() => void) | null; },
		set onended(handler) { element.onended = handler; },
		play: () => element.play(),
		pause: () => element.pause(),
		dispose: () => URL.revokeObjectURL(url)
	};
}

/** The original's playAlarmChime: the short two-tone chime, behind a master gain the volume sets. */
export function browserAlarmChime(gain: number, onEnded: () => void): AlarmChime | null {
	if (typeof AudioContext === 'undefined') return null;
	try {
		const ctx = new AudioContext();
		const close = () => {
			if (ctx.state !== 'closed') ctx.close().catch((err) => console.warn('Failed to close the alarm chime:', err));
		};
		const master = ctx.createGain();
		master.gain.value = gain;
		master.connect(ctx.destination);
		const envelope = ctx.createGain();
		envelope.connect(master);
		[880, 1320].forEach((frequency, i) => {
			const start = ctx.currentTime + i * 0.15;
			const osc = ctx.createOscillator();
			osc.frequency.value = frequency;
			osc.connect(envelope);
			envelope.gain.setValueAtTime(0.3, start);
			envelope.gain.exponentialRampToValueAtTime(0.001, start + 0.15);
			osc.start(start);
			osc.stop(start + 0.15);
			if (i === 1) {
				osc.onended = () => {
					close();
					onEnded();
				};
			}
		});
		return { setVolume: (value) => (master.gain.value = value), stop: close };
	} catch (err) {
		console.error('Failed to play the alarm chime:', err);
		return null;
	}
}
