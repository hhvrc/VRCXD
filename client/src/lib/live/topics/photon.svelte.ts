import { live } from '#lib/api/live.svelte.js';
import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import { photonCodec, type PhotonSnapshot } from './photon.js';

const EMPTY: PhotonSnapshot = { enabled: false, master: 0, currentUser: 0, players: [], timeouts: [], events: [], previousEvents: [] };

// Player List and the notification filter dialog share a single lobby per account.
export class PhotonLobby {
	#handle = $state.raw<TopicHandle<PhotonSnapshot>>();

	get status() {
		return live.connected ? this.#handle?.status : 'connecting';
	}

	get snapshot() {
		return this.status === 'live' ? this.#handle?.value ?? EMPTY : EMPTY;
	}

	watch(account: string) {
		const handle = subscribeTopic('photon', account, photonCodec);
		this.#handle = handle;
		return () => {
			handle.release();
			if (this.#handle === handle) this.#handle = undefined;
		};
	}
}
