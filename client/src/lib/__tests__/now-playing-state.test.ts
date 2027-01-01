import { beforeEach, describe, expect, test, vi } from 'vitest';
import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import type { ServerEvent } from '../gen/vrcx_live_pb.js';
import { InstanceVisitChangedSchema, NowPlayingSpecSchema, ServerEventSchema } from '../gen/vrcx_live_pb.js';
import type { GameLogRow } from '../activity/game-log-sessions.js';
import type { GameLogState } from '../live/topics/game-log.js';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: { get } }));
const hooks = vi.hoisted(() => ({ reconnect: new Set<() => void>(), events: [] as ((event: ServerEvent) => void)[] }));
vi.mock('#lib/api/live.svelte.js', () => ({
	onReconnect: (listener: () => void) => (hooks.reconnect.add(listener), () => hooks.reconnect.delete(listener)),
	onLiveEvent: (listener: (event: ServerEvent) => void) => (hooks.events.push(listener), () => (hooks.events = hooks.events.filter((l) => l !== listener))) }));

type Listener = (value: GameLogState | undefined, status: string) => void;
const topic = vi.hoisted(() => ({
	value: undefined as unknown,
	listeners: [] as Listener[],
	accounts: [] as string[],
	released: 0,
	send(value: GameLogState | undefined) {
		this.value = value;
		for (const listener of this.listeners) listener(value, 'live');
	}
}));
vi.mock('#lib/live/topics/game-log.svelte.js', () => ({
	gameLogTopic: (account: string) => {
		topic.accounts.push(account);
		const mine: Listener[] = [];
		return {
			get value() {
				return topic.value;
			},
			status: 'live',
			listen(listener: Listener) {
				mine.push(listener);
				topic.listeners.push(listener);
				listener(topic.value as GameLogState | undefined, 'live');
				return () => {};
			},
			release() {
				topic.released++;
				topic.listeners = topic.listeners.filter((l) => !mine.includes(l));
			}
		};
	}
}));

const { NowPlayingState } = await import('../activity/now-playing.svelte.js');

const row = (key: string, type: string, fields: Partial<GameLogRow> = {}): GameLogRow => ({ key, id: 1, type, createdAt: new Date(Date.now() - 20_000).toISOString(), isFriend: false, isFavorite: false, ...fields });
const play = (url = 'https://youtu.be/a', fields: Partial<GameLogRow> = {}) => row(`VideoPlay:${url}`, 'VideoPlay', { videoUrl: url, videoName: 'Song', displayName: 'Bob', videoPos: 0, videoLength: 600, ...fields });
const state = (currentVideoPlay?: GameLogRow, rows: GameLogRow[] = []): GameLogState => ({ rows, currentVideoPlay });
const send = (event: ServerEvent['event']) => hooks.events.forEach((listener) => listener(create(ServerEventSchema, { event })));

beforeEach(() => {
	topic.value = undefined;
	topic.listeners = [];
	topic.accounts = [];
	topic.released = 0;
	hooks.events = [];
	hooks.reconnect.clear();
	get.mockReset();
});

// Now Playing reads the video from the game_log topic instead of GET game-log on each visit and game log event.
describe('now playing from the game log topic', () => {
	test("the topic's video is what plays, and nothing is read over REST", () => {
		topic.value = state(play());
		const player = new NowPlayingState();
		const stop = player.follow('usr_me');
		expect(topic.accounts).toEqual(['usr_me']);
		expect(player.playing).toMatchObject({ url: 'https://youtu.be/a', name: 'Song (Bob)', length: 600 });
		expect(get).not.toHaveBeenCalled();
		stop();
		expect(topic.released).toBe(1);
	});

	test('nothing plays until the topic has delivered, and its snapshot then shows the play', () => {
		const player = new NowPlayingState();
		player.follow('usr_me');
		expect(player.playing).toBeNull();
		topic.send(state(play()));
		expect(player.playing?.url).toBe('https://youtu.be/a');
	});

	test('a new play replaces the video, and the account moving on (no video) clears it', () => {
		const player = new NowPlayingState();
		player.follow('usr_me');
		topic.send(state(play('https://youtu.be/a')));
		topic.send(state(play('https://youtu.be/b'), [row('Event:1', 'Event')]));
		expect(player.playing?.url).toBe('https://youtu.be/b');
		topic.send(state(undefined, [row('Location:2', 'Location')]));
		expect(player.playing).toBeNull();
	});

	test('a delta that does not change the video leaves what plays, with its seek, as it is', () => {
		const player = new NowPlayingState();
		player.follow('usr_me');
		const video = play();
		topic.send(state(video));
		const playing = player.playing;
		// Another row arrives: the state is a new object but the video is the same row.
		topic.send(state(video, [row('OnPlayerJoined:5', 'OnPlayerJoined')]));
		expect(player.playing).toBe(playing);
	});

	test("a video that is older than the topic's rows still plays, as the REST read had it", () => {
		topic.value = state(play('https://youtu.be/long', { createdAt: new Date(Date.now() - 3_600_000).toISOString(), videoLength: 7200 }), [row('Event:9', 'Event')]);
		const player = new NowPlayingState();
		player.follow('usr_me');
		expect(player.playing?.url).toBe('https://youtu.be/long');
	});

	test("a finished video is not shown, and a producer's media is not replaced by the stored play", () => {
		topic.value = state(play('https://youtu.be/a', { createdAt: new Date(Date.now() - 700_000).toISOString() }));
		const player = new NowPlayingState();
		player.follow('usr_me');
		expect(player.playing).toBeNull();

		topic.send(state());
		send({ case: 'nowPlayingSpec', value: create(NowPlayingSpecSchema, { accountId: 'usr_me', videoUrl: 'https://example.com/v', name: 'Show', length: 100, speed: 1, position: 0, loggedAt: timestampFromMs(Date.now()) }) });
		expect(player.playing?.clock).toBeDefined();
		topic.send(state(play('https://youtu.be/z')));
		expect(player.playing?.url).toBe('https://example.com/v');
	});

	test('reconnecting drops a missed producer stop and accepts even the same video row', () => {
		const video = play();
		topic.value = state(video);
		const player = new NowPlayingState();
		const stop = player.follow('usr_me');
		send({ case: 'nowPlayingSpec', value: create(NowPlayingSpecSchema, {
			accountId: 'usr_me', videoUrl: 'https://example.com/v', paused: true, loggedAt: timestampFromMs(Date.now())
		}) });
		expect(player.playing?.clock?.paused).toBe(true);
		for (const reconnect of hooks.reconnect) reconnect();
		expect(player.playing).toBeNull();
		topic.send(state(video));
		expect(player.playing?.url).toBe(video.videoUrl);
		stop();
		expect(hooks.reconnect.size).toBe(0);
		expect(player.playing).toBeNull();
		expect(get).not.toHaveBeenCalled();
	});

	test('a cleared spec shows the topic\'s video again, and one for another account is ignored', () => {
		topic.value = state(play());
		const player = new NowPlayingState();
		player.follow('usr_me');
		send({ case: 'nowPlayingSpec', value: create(NowPlayingSpecSchema, { accountId: 'usr_other', cleared: true, loggedAt: timestampFromMs(Date.now()) }) });
		expect(player.playing?.url).toBe('https://youtu.be/a');
		send({ case: 'nowPlayingSpec', value: create(NowPlayingSpecSchema, { accountId: 'usr_me', cleared: true, loggedAt: timestampFromMs(Date.now()) }) });
		expect(player.playing?.url).toBe('https://youtu.be/a');
	});

	test("visits and game log events read nothing: the topic says when the video changed", async () => {
		topic.value = state(play());
		const player = new NowPlayingState();
		player.follow('usr_me');
		send({ case: 'visit', value: create(InstanceVisitChangedSchema, { userId: 'usr_me', instanceLocation: 'wrld_a:1', joined: true, source: 'game_log' }) });
		await new Promise((resolve) => setTimeout(resolve, 1200));
		expect(get).not.toHaveBeenCalled();
	});

	test('following again after the game closed shows the stored video once more', () => {
		topic.value = state(play());
		const player = new NowPlayingState();
		player.follow('usr_me')();
		player.clear();
		expect(player.playing).toBeNull();
		player.follow('usr_me');
		expect(player.playing?.url).toBe('https://youtu.be/a');
	});
});
