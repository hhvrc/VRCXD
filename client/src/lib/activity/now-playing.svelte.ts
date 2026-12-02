import { accountPath, api } from '#lib/api/client.js';
import { onLiveEvent } from '#lib/api/live.svelte.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import { debounce } from '#lib/helpers/debounce.js';
import { applyPosition, applySpec, elapsed, fromGameLogRow, isOver, type NowPlaying, type Seek } from './now-playing.js';

// The status bar's Now Playing (now-playing.ts) as state: read from the newest stored play, then
// kept current by the live nowPlayingSpec and nowPlayingPosition events and reread after your own
// move or game log. Its play position comes from the desktop's video events, which the server
// does not keep, so a stored play without them only knows where it started.
export class NowPlayingState {
	playing = $state<NowPlaying | null>(null);
	/** The clock the progress is read against, in seconds; tick() moves it. */
	now = $state(Date.now() / 1000);
	readonly elapsed = $derived(elapsed(this.playing, this.now));
	#seek: Seek | null = null;

	clear() {
		this.playing = null;
	}

	/** Each second while a video with a length plays: the progress moves, and a finished video goes. */
	tick() {
		this.now = Date.now() / 1000;
		if (isOver(this.playing, this.now)) this.playing = null;
	}

	async load(account: string) {
		if (this.playing?.clock) return;
		try {
			const [last] = await api.get<GameLogRow[]>(accountPath(account, '/game-log'), { types: 'Location,VideoPlay', limit: 1 });
			if (account !== vrchatAuth.ownerUserId || this.playing?.clock) return;
			this.now = Date.now() / 1000;
			const read = fromGameLogRow(last, this.#seek, this.now);
			this.playing = read.playing;
			this.#seek = read.seek;
		} catch (err) {
			// Keeps what it showed; a refresh nobody asked for is not worth a toast.
			console.error('Failed to read the video playing:', err);
		}
	}

	/** Follows the account's Now Playing until the returned stop is called. */
	follow(account: string): () => void {
		void this.load(account);
		const reload = debounce(() => this.load(account), { wait: 1000 });
		const unsubscribe = onLiveEvent((event) => {
			const e = event.event;
			if (e.case === 'nowPlayingSpec') {
				if (e.value.accountId !== account) return;
				this.playing = applySpec(e.value);
				this.now = Date.now() / 1000;
				if (!this.playing) void this.load(account);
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
				return;
			}
			// Your own move or your game log, not anyone else's (the stream carries every account's).
			if ((e.case === 'visit' && e.value.userId === account) || (e.case === 'gameLog' && e.value.accountId === account)) reload();
		});
		return () => {
			reload.cancel();
			unsubscribe();
		};
	}
}
