import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import { ApiError } from '#lib/api/client.js';
import type { FriendLogEntry } from '#lib/api/types.js';
import { LogTable } from '#lib/activity/log-table.svelte.js';
import { hideFriendLogEntry } from '#lib/people/friends-api.js';
import { friendLogCodec } from './friend-log.js';

export const friendLogTopic = (account: string) => subscribeTopic('friend_log', account, friendLogCodec);

export class FriendLogTable extends LogTable<FriendLogEntry> {
	#topic?: TopicHandle<FriendLogEntry[]>;
	#hidden = new Set<string>();
	closed = $state(false);

	follow(account: string) {
		const topic = friendLogTopic(account);
		this.#topic = topic;
		topic.listen((rows, status) => {
			this.closed = status === 'closed';
			this.loading = status === 'connecting';
			if (!rows || status !== 'live') {
				this.rows = [];
				return;
			}
			if (this.#hidden.size) {
				const present = new Set(rows.map((r) => r.key));
				for (const key of this.#hidden) if (!present.has(key)) this.#hidden.delete(key);
			}
			this.rows = rows.filter((row) => !this.#hidden.has(row.key));
		});
		return () => {
			topic.release();
			this.#topic = undefined;
			this.#hidden.clear();
			this.rows = [];
			this.confirming = undefined;
			this.error = '';
		};
	}

	// Keep an optimistic hide across unrelated deltas until the topic confirms it.
	async hide(key: string) {
		const topic = this.#topic;
		if (!topic) return;
		this.#hidden.add(key);
		this.rows = this.rows.filter((row) => row.key !== key);
		this.confirming = undefined;
		this.error = '';
		try {
			await hideFriendLogEntry(key);
		} catch (err) {
			if (topic !== this.#topic) return;
			this.#hidden.delete(key);
			this.error = ApiError.from(err).message;
			if (topic.status === 'live') this.rows = topic.value?.filter((row) => !this.#hidden.has(row.key)) ?? [];
		}
	}
}
