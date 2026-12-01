import { describe, expect, it, vi } from 'vitest';
import {
	ALARM_AUDIO_TYPES,
	ALARM_SOUND_ACCEPT,
	ALARM_SOUND_MAX_BYTES,
	AlarmPlayer,
	alarmGain,
	alarmSoundName,
	alarmSoundType,
	validateAlarmSound,
	type AlarmAudio,
	type AlarmSoundStore,
	type StoredAlarmSound
} from '../notifications/alarm-sound.js';

// The alarm's sound: the original's custom alarm sound (legacy/src/stores/settings/notifications.js:
// audioMimeTypes, browseNotificationAlarmSound, playNotificationAlarm, stopNotificationAlarm,
// setNotificationAlarmVolume), with the file kept in the browser in place of a path on the PC.
// Whether the alarm sounds at all is the server's (NotificationDeciderTests and
// NotificationRouterTests there); nothing here decides that.

const ME = 'usr_me';

function memoryStore(initial: Record<string, StoredAlarmSound> = {}) {
	const kept = new Map(Object.entries(initial));
	const store: AlarmSoundStore = {
		load: async (account) => kept.get(account),
		save: async (account, sound) => void kept.set(account, sound),
		remove: async (account) => void kept.delete(account)
	};
	return { kept, store };
}

type FakeAudio = AlarmAudio & { sound: StoredAlarmSound; playing: boolean; disposed: boolean; end(): void };

/** A player over fakes: what was started, at what gain, and what the buttons were told. */
function setup(options: { kept?: Record<string, StoredAlarmSound>; playFails?: boolean; noAudio?: boolean; noChime?: boolean } = {}) {
	const { kept, store } = memoryStore(options.kept);
	const audios: FakeAudio[] = [];
	const chimes: { gain: number; stopped: boolean; end(): void }[] = [];
	const playing: boolean[] = [];
	const player = new AlarmPlayer({
		store,
		createAudio: (sound) => {
			if (options.noAudio) return null;
			const audio: FakeAudio = {
				sound,
				volume: 1,
				currentTime: 7,
				onended: null,
				playing: false,
				disposed: false,
				play: async () => {
					if (options.playFails) throw new Error('NotSupportedError');
					audio.playing = true;
				},
				pause: () => void (audio.playing = false),
				dispose: () => void (audio.disposed = true),
				end: () => audio.onended?.()
			};
			audios.push(audio);
			return audio;
		},
		playChime: (gain, onEnded) => {
			if (options.noChime) return null;
			const chime = { gain, stopped: false, end: onEnded };
			chimes.push(chime);
			return { setVolume: (value) => void (chime.gain = value), stop: () => void (chime.stopped = true) };
		},
		onPlaying: (value) => void playing.push(value)
	});
	return { player, kept, audios, chimes, playing, isPlaying: () => playing.at(-1) ?? false };
}

// The player reads only a file's name and size and hands the rest to the store, so a test's file needs no bytes.
const file = (name: string, size = 1000) => ({ name, size }) as unknown as Blob & { name: string };
const ding: StoredAlarmSound = { name: 'ding.mp3', type: 'audio/mpeg', data: new Blob(['x']) };

describe('which files may be the alarm sound', () => {
	it("takes the original's audio types by extension, whatever the case", () => {
		expect(Object.keys(ALARM_AUDIO_TYPES)).toEqual(['.mp3', '.wav', '.ogg', '.oga', '.opus', '.flac', '.m4a', '.mp4', '.aac', '.webm', '.weba']);
		expect(alarmSoundType('ding.mp3')).toBe('audio/mpeg');
		expect(alarmSoundType('Ding.WAV')).toBe('audio/wav');
		expect(alarmSoundType('a.b.opus')).toBe('audio/ogg');
		expect(alarmSoundType('clip.mp4')).toBe('audio/mp4');
		expect(alarmSoundType('voice.weba')).toBe('audio/webm');
		expect(alarmSoundType('notes.txt')).toBeNull();
		expect(alarmSoundType('mp3')).toBeNull();
		expect(alarmSoundType('')).toBeNull();
		expect(ALARM_SOUND_ACCEPT).toBe('.mp3,.wav,.ogg,.oga,.opus,.flac,.m4a,.mp4,.aac,.webm,.weba');
	});

	it('refuses a file over 50 MB, an empty one and one of another type', () => {
		expect(ALARM_SOUND_MAX_BYTES).toBe(50 * 1024 * 1024);
		expect(validateAlarmSound({ name: 'ding.flac', size: ALARM_SOUND_MAX_BYTES })).toBe('audio/flac');
		expect(validateAlarmSound({ name: 'ding.flac', size: ALARM_SOUND_MAX_BYTES + 1 })).toBeNull();
		expect(validateAlarmSound({ name: 'ding.flac', size: 0 })).toBeNull();
		expect(validateAlarmSound({ name: 'ding.exe', size: 10 })).toBeNull();
	});

	it("shows a name without its folders, as the original shows the path's last part", () => {
		expect(alarmSoundName('C:\\Sounds\\ding.mp3')).toBe('ding.mp3');
		expect(alarmSoundName('/home/me/ding.ogg')).toBe('ding.ogg');
		expect(alarmSoundName('ding.ogg')).toBe('ding.ogg');
	});

	it('reads the 0 to 100 volume as a gain', () => {
		expect(alarmGain(100)).toBe(1);
		expect(alarmGain(35)).toBe(0.35);
		expect(alarmGain(0)).toBe(0);
		expect(alarmGain(250)).toBe(1);
		expect(alarmGain(-5)).toBe(0);
		expect(alarmGain(Number.NaN)).toBe(1);
	});
});

describe('choosing and resetting the sound', () => {
	it('keeps a valid file in this browser under the account, with the type its extension gives', async () => {
		const { player, kept } = setup();
		const sound = await player.choose(ME, file('C:\\Sounds\\Ding.OGG'));
		expect(sound).toMatchObject({ name: 'Ding.OGG', type: 'audio/ogg' });
		expect(kept.get(ME)).toBe(sound);
		expect(await player.kept(ME)).toBe('Ding.OGG');
		// Another account of this browser has none.
		expect(await player.kept('usr_other')).toBeNull();
	});

	it('refuses an invalid file and leaves what was kept', async () => {
		const { player, kept } = setup({ kept: { [ME]: ding } });
		expect(await player.choose(ME, file('notes.txt'))).toBeNull();
		expect(await player.choose(ME, file('huge.wav', ALARM_SOUND_MAX_BYTES + 1))).toBeNull();
		expect(kept.get(ME)).toBe(ding);
	});

	it('stops what is playing when a file is chosen or the sound is reset', async () => {
		const { player, kept, audios, isPlaying } = setup({ kept: { [ME]: ding } });
		await player.play(ME, 100, true);
		expect(isPlaying()).toBe(true);
		await player.choose(ME, file('other.wav'));
		expect(isPlaying()).toBe(false);
		expect(audios[0]).toMatchObject({ playing: false, currentTime: 0, disposed: true });

		await player.play(ME, 100, true);
		expect(audios[1].sound.name).toBe('other.wav');
		await player.clear(ME);
		expect(isPlaying()).toBe(false);
		expect(kept.has(ME)).toBe(false);
		expect(await player.kept(ME)).toBeNull();
	});

	it('says it keeps nothing when the store cannot be read', async () => {
		const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
		const player = new AlarmPlayer({
			store: { load: () => Promise.reject(new Error('blocked')), save: async () => {}, remove: async () => {} },
			createAudio: () => null,
			playChime: () => null,
			onPlaying: () => {}
		});
		expect(await player.kept(ME)).toBeNull();
		warn.mockRestore();
	});
});

describe('playing the alarm', () => {
	it('plays the default chime at the volume asked when the account has no sound of its own', async () => {
		const { player, audios, chimes, isPlaying } = setup({ kept: { [ME]: ding } });
		await player.play(ME, 40, false);
		// The file this browser happens to keep is not played unless the account's settings name one.
		expect(audios).toHaveLength(0);
		expect(chimes).toHaveLength(1);
		expect(chimes[0].gain).toBe(0.4);
		expect(isPlaying()).toBe(true);
		chimes[0].end();
		expect(isPlaying()).toBe(false);
	});

	it('plays the file this browser keeps when the account has a sound of its own', async () => {
		const { player, audios, chimes, isPlaying } = setup({ kept: { [ME]: ding } });
		await player.play(ME, 35, true);
		expect(chimes).toHaveLength(0);
		expect(audios[0]).toMatchObject({ sound: ding, playing: true, volume: 0.35 });
		expect(isPlaying()).toBe(true);
		audios[0].end();
		expect(isPlaying()).toBe(false);
		expect(audios[0].disposed).toBe(true);
	});

	it('falls back to the default chime when this browser keeps no file for the account', async () => {
		const { player, audios, chimes, isPlaying } = setup();
		await player.play(ME, 80, true);
		expect(audios).toHaveLength(0);
		expect(chimes[0].gain).toBe(0.8);
		expect(isPlaying()).toBe(true);
	});

	it('falls back to the default chime when the file will not play', async () => {
		const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
		const { player, audios, chimes, isPlaying } = setup({ kept: { [ME]: ding }, playFails: true });
		await player.play(ME, 60, true);
		expect(audios[0].disposed).toBe(true);
		expect(chimes).toHaveLength(1);
		expect(chimes[0].gain).toBe(0.6);
		expect(isPlaying()).toBe(true);
		warn.mockRestore();
	});

	it('falls back to the default chime when the store cannot be read or there is no audio element', async () => {
		const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
		const broken = setup();
		broken.kept.get = () => {
			throw new Error('blocked');
		};
		await broken.player.play(ME, 100, true);
		expect(broken.chimes).toHaveLength(1);

		const none = setup({ kept: { [ME]: ding }, noAudio: true });
		await none.player.play(ME, 100, true);
		expect(none.chimes).toHaveLength(1);
		warn.mockRestore();
	});

	it('is not shown as playing where the browser has no audio at all', async () => {
		const { player, isPlaying } = setup({ noChime: true });
		await player.play(ME, 100, false);
		expect(isPlaying()).toBe(false);
	});

	it('stop ends the chime or the file and rewinds it', async () => {
		const chimed = setup();
		await chimed.player.play(ME, 100, false);
		chimed.player.stop();
		expect(chimed.chimes[0].stopped).toBe(true);
		expect(chimed.isPlaying()).toBe(false);
		// The chime's own end, arriving after the stop, changes nothing.
		chimed.chimes[0].end();
		expect(chimed.isPlaying()).toBe(false);

		const filed = setup({ kept: { [ME]: ding } });
		await filed.player.play(ME, 100, true);
		filed.player.stop();
		expect(filed.audios[0]).toMatchObject({ playing: false, currentTime: 0, disposed: true });
		expect(filed.isPlaying()).toBe(false);
	});

	it('starting again ends what was playing, so two alarms never sound over each other', async () => {
		const { player, audios, chimes, isPlaying } = setup({ kept: { [ME]: ding } });
		await player.play(ME, 100, true);
		await player.play(ME, 100, false);
		expect(audios[0]).toMatchObject({ playing: false, disposed: true });
		expect(chimes).toHaveLength(1);
		await player.play(ME, 100, false);
		expect(chimes[0].stopped).toBe(true);
		expect(chimes).toHaveLength(2);
		// The first chime's end does not stop the second being shown as playing.
		chimes[0].end();
		expect(isPlaying()).toBe(true);
	});

	it('a stop while the file is still being read plays nothing', async () => {
		let release: (sound: StoredAlarmSound) => void = () => {};
		const created: StoredAlarmSound[] = [];
		const chimes: number[] = [];
		const player = new AlarmPlayer({
			store: { load: () => new Promise((resolve) => (release = resolve)), save: async () => {}, remove: async () => {} },
			createAudio: (sound) => {
				created.push(sound);
				return { volume: 1, currentTime: 0, onended: null, play: async () => {}, pause: () => {}, dispose: () => {} };
			},
			playChime: (gain) => {
				chimes.push(gain);
				return { setVolume: () => {}, stop: () => {} };
			},
			onPlaying: () => {}
		});
		const started = player.play(ME, 100, true);
		player.stop();
		release(ding);
		await started;
		expect(chimes).toHaveLength(0);
		expect(created).toHaveLength(1);
	});

	it('the volume slider is heard at once in what is sounding', async () => {
		const filed = setup({ kept: { [ME]: ding } });
		await filed.player.play(ME, 100, true);
		filed.player.setVolume(20);
		expect(filed.audios[0].volume).toBe(0.2);

		const chimed = setup();
		await chimed.player.play(ME, 100, false);
		chimed.player.setVolume(55);
		expect(chimed.chimes[0].gain).toBe(0.55);
		// Nothing sounding: nothing to change, and nothing starts.
		const idle = setup();
		idle.player.setVolume(10);
		expect(idle.chimes).toHaveLength(0);
	});
});
