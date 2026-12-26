import { onLiveEvent, onReconnect } from '#lib/api/live.svelte.js';
import { gameLogTopic } from '#lib/live/topics/game-log.svelte.js';
import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import { applyPosition, applySpec, elapsed, fromGameLogRow, isOver, type NowPlaying, type Seek } from './now-playing.js';

// The status bar's Now Playing (now-playing.ts) as state: read from the game_log topic's
// current_video_play (the row GET game-log?types=Location,VideoPlay&limit=1 gave, which changes
// when your own move or game log does), then kept current by the live nowPlayingSpec and
// nowPlayingPosition events. Its play position comes from the desktop's video events, which the
// server does not keep, so a stored play without them only knows where it started.
export class NowPlayingState {
	playing = $state<NowPlaying | null>(null);
	/** The clock the progress is read against, in seconds; tick() moves it. */
	now = $state(Date.now() / 1000);
	readonly elapsed = $derived(elapsed(this.playing, this.now));
	#seek: Seek | null = null;

	clear() {
		this.#seek = null;
		this.playing = null;
	}

	/** Each second while a video with a length plays: the progress moves, and a finished video goes. */
	tick() {
		this.now = Date.now() / 1000;
		if (isOver(this.playing, this.now)) this.playing = null;
	}

	/** What the account's newest Location or VideoPlay row says plays, unless a producer's own media does. */
	#show(video: GameLogRow | undefined) {
		if (this.playing?.clock) return;
		this.now = Date.now() / 1000;
		const read = fromGameLogRow(video, this.#seek, this.now);
		this.playing = read.playing;
		this.#seek = read.seek;
	}

	/** Follows the account's Now Playing until the returned stop is called. */
	follow(account: string): () => void {
		const topic = gameLogTopic(account);
		// The topic says when the video changed: its snapshot, or a delta with current_video_play. A
		// state whose video is the row already shown (a player joined) leaves what plays alone.
		let shown: { video: GameLogRow | undefined } | undefined;
		// A producer may have stopped or sought while disconnected. Its events are
		// not replayed, so let the next game log snapshot establish playback.
		const stopReconnect = onReconnect(() => {
			shown = undefined;
			this.clear();
		});
		const stopTopic = topic.listen((state) => {
			if (!state || (shown && shown.video === state.currentVideoPlay)) return;
			shown = { video: state.currentVideoPlay };
			this.#show(state.currentVideoPlay);
		});
		const unsubscribe = onLiveEvent((event) => {
			const e = event.event;
			if (e.case === 'nowPlayingSpec') {
				if (e.value.accountId !== account) return;
				this.playing = applySpec(e.value);
				this.now = Date.now() / 1000;
				if (!this.playing) this.#show(topic.value?.currentVideoPlay);
				return;
			}
			if (e.case === 'nowPlayingPosition') {
				if (e.value.accountId !== account) return;
				const applied = applyPosition(this.playing, e.value);
				if (!applied) return;
				this.#seek = applied.seek;
				if (applied.playing !== this.playing) {
					this.playing = applied.playing;
					this.now = Date.now() / 1000;
				}
			}
		});
		return () => {
			stopReconnect();
			unsubscribe();
			stopTopic();
			topic.release();
			this.clear();
		};
	}
}
