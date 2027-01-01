import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import type { ControlSnapshot, ControlValue, VoiceProfile } from '../avatars/voice-controls-api.js';
import { VoiceControls } from '../avatars/voice-controls.svelte.js';

const http = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: http }));
const { ApiError } = await import('../api/client.js');

const base = '/1/accounts/usr_me';
let values: Record<string, ControlValue>;
let avatarId: string | undefined;
let profile: VoiceProfile;
let store: VoiceControls;

const snapshot = (): ControlSnapshot => ({
	avatarId,
	controls: avatarId ? Object.entries(values).map(([key, value]) => ({ key, label: key, menu: '', kind: typeof value === 'boolean' ? 'bool' : 'float', aliases: [], value })) : [],
	diagnostics: [{ at: '2026-01-01T00:00:00Z', stage: 'voice', message: 'old' }, { at: '2026-01-01T00:00:05Z', stage: 'editor', message: 'new' }]
});
const shown = (key: string) => store.controls.find((c) => c.key === key)?.value;
const settle = () => vi.advanceTimersByTimeAsync(0);
const conflict = () => new ApiError(409, undefined, 'changed');

beforeEach(async () => {
	vi.useFakeTimers();
	values = { Hat: false, Hair: false, Glow: 0 };
	avatarId = 'avtr_a';
	profile = {
		revision: 4, avatars: { Red: 'avtr_a' }, presets: {}, phrases: {}, preferences: {}, matches: [{ phrase: 'red' }],
		controls: [{ avatarId: 'avtr_a', key: 'Hat', aliases: [], inverted: true, links: ['Hair'] }]
	};
	http.get.mockReset().mockImplementation(async (path: string) => {
		if (path === `${base}/voice-controls`) return snapshot();
		if (path === `${base}/voice-profile`) return structuredClone(profile);
		return [{ avatar: { id: 'avtr_a', name: 'Cat' } }];
	});
	http.post.mockReset().mockImplementation(async (path: string, body: VoiceProfile) => {
		if (path === `${base}/voice-controls`) return undefined;
		profile = { ...body, revision: body.revision + 1 };
		return structuredClone(profile);
	});
	store = new VoiceControls('usr_me');
	store.start();
	await settle();
});
afterEach(() => {
	store.stop();
	vi.useRealTimers();
});

test('reads the avatar, its name and the profile with everything a save has to send back', () => {
	expect(store.live).toBe(true);
	expect(store.avatar?.name).toBe('Cat');
	expect(http.get).toHaveBeenCalledWith(`${base}/voice-profile`, { includeMatches: true, includeControls: true });
	expect(store.diagnostics.map((d) => d.message)).toEqual(['new', 'old']);
});

test('a switch sends only itself, shows its links at once, and is done when the game has them', async () => {
	let done = false;
	const change = store.set('Hat', true).then(() => (done = true));
	await settle();
	expect(http.post).toHaveBeenCalledExactlyOnceWith(`${base}/voice-controls`, { avatarId: 'avtr_a', values: { Hat: true } });
	expect([shown('Hat'), shown('Hair')]).toEqual([true, true]);
	await vi.advanceTimersByTimeAsync(2000);
	expect(done).toBe(false);
	expect(shown('Hat')).toBe(true);

	values = { ...values, Hat: true, Hair: true };
	await vi.advanceTimersByTimeAsync(1000);
	await change;
	expect(store.applying).toBe(0);
	expect(shown('Hat')).toBe(true);
});

test('a change the game does not take fails and goes back', async () => {
	const change = expect(store.set('Glow', 0.5)).rejects.toThrow('did not take');
	await settle();
	expect(shown('Glow')).toBe(0.5);
	await vi.advanceTimersByTimeAsync(10_000);
	await change;
	expect(shown('Glow')).toBe(0);
	expect(store.applying).toBe(0);
});

test('a refused change says why and goes back', async () => {
	http.post.mockRejectedValueOnce(new ApiError(409, undefined, 'Another avatar is worn now'));
	await expect(store.set('Glow', 0.5)).rejects.toThrow('Another avatar');
	expect(shown('Glow')).toBe(0);
});

test('the newer of two changes to one control stands, and the older one does not wait for its own value', async () => {
	const first = store.set('Glow', 0.2);
	const second = store.set('Glow', 0.8);
	await settle();
	await first;
	expect(shown('Glow')).toBe(0.8);
	values = { ...values, Glow: 0.8 };
	await vi.advanceTimersByTimeAsync(1000);
	await second;
	expect(http.post.mock.calls.map(([, body]) => body.values.Glow)).toEqual([0.2, 0.8]);
});

test('another avatar ends a change under way and the search', async () => {
	store.startPicking();
	const change = expect(store.set('Glow', 0.5)).rejects.toThrow('avatar changed');
	await settle();
	avatarId = 'avtr_b';
	await vi.advanceTimersByTimeAsync(1000);
	await change;
	expect(store.picking).toBe(false);
	expect(store.avatar).toBeUndefined();
	expect(shown('Glow')).toBe(0);
});

test('finding lists what changes in the game, not what this page changes', async () => {
	store.startPicking();
	const change = store.set('Glow', 0.5);
	values = { ...values, Glow: 0.5 };
	await vi.advanceTimersByTimeAsync(1000);
	await change;
	expect(store.picked).toEqual([]);

	values = { ...values, Hair: true };
	await vi.advanceTimersByTimeAsync(1000);
	expect(store.picked).toEqual(['Hair']);
});

test('a change the game refused is not found as one made in the game', async () => {
	store.startPicking();
	const change = expect(store.set('Glow', 0.5)).rejects.toThrow();
	await vi.advanceTimersByTimeAsync(12_000);
	await change;
	expect(store.picked).toEqual([]);
});

test('an edit is made on the profile as it is now, again when another save came between', async () => {
	// The PC learned something after the page read the profile, and again during the first save.
	profile = { ...profile, revision: 7, matches: [{ phrase: 'red' }, { phrase: 'blue' }] };
	http.post.mockImplementationOnce(async () => {
		profile = { ...profile, revision: 8, phrases: { hi: 'who joined' } };
		throw conflict();
	});
	const edit = { avatarId: 'avtr_a', key: 'Glow', aliases: ['shine'], inverted: null, links: [] };
	await store.saveEdit(edit);

	const [, saved] = http.post.mock.calls.at(-1)!;
	expect(saved).toEqual({
		revision: 8, avatars: { Red: 'avtr_a' }, presets: {}, phrases: { hi: 'who joined' }, preferences: {}, matches: [{ phrase: 'red' }, { phrase: 'blue' }],
		controls: [{ avatarId: 'avtr_a', key: 'Hat', aliases: [], inverted: true, links: ['Hair'] }, edit]
	});
	expect(store.profile?.revision).toBe(9);
	expect(store.saving).toBe(false);
});

test('a save that keeps meeting others gives up, and any other failure is not tried again', async () => {
	http.post.mockRejectedValue(conflict());
	await expect(store.deletePreset('x')).rejects.toThrow('changed');
	expect(http.post).toHaveBeenCalledTimes(3);
	http.post.mockReset().mockRejectedValue(new ApiError(400, undefined, 'Invalid'));
	await expect(store.deletePreset('x')).rejects.toThrow('Invalid');
	expect(http.post).toHaveBeenCalledTimes(1);
});

test('a preset name taken elsewhere meanwhile is not overwritten', async () => {
	profile = { ...profile, presets: { cozy: { avatarId: 'avtr_b', values: { Hat: true } } } };
	await expect(store.savePreset('Cozy', { avatarId: 'avtr_a', values: { Hat: true } })).rejects.toThrow('already exists');
	expect(http.post).not.toHaveBeenCalled();
});

test('a failed read keeps the last controls but not as live, and the next one brings them back', async () => {
	http.get.mockRejectedValueOnce(new ApiError(0, undefined, 'offline'));
	await vi.advanceTimersByTimeAsync(2000);
	expect(store.error).toBe('offline');
	expect(store.live).toBe(false);
	expect(store.controls).toHaveLength(3);
	await vi.advanceTimersByTimeAsync(2000);
	expect(store.live).toBe(true);
});

test('nothing is asked for after the page is left', async () => {
	store.stop();
	http.get.mockClear();
	await vi.advanceTimersByTimeAsync(20_000);
	expect(http.get).not.toHaveBeenCalled();
});
