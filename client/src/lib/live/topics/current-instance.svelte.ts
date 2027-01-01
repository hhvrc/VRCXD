import { untrack } from 'svelte';
import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import { CURRENT_INSTANCE_TOPIC, currentInstanceCodec, NO_INSTANCE, type CurrentInstance } from '#lib/live/topics/current-instance.js';

/** The instance the account's game is in and who is there, as the server keeps it: shared, so every holder reads one subscription. Release when done. */
export function currentInstanceTopic(account: string): TopicHandle<CurrentInstance> {
	return subscribeTopic(CURRENT_INSTANCE_TOPIC, account, currentInstanceCodec);
}

/** How long the topic may take to deliver before the page says it is waiting for the live connection. */
export const CURRENT_INSTANCE_WAIT_MS = 4000;

/**
 * One view's hold on the account's current instance (the Player List page, the dashboard widget):
 * the topic's value as runes, and whether it has come at all. Nothing else reads the instance, so
 * a socket that has not delivered it is said (`waiting`), not shown as "not in an instance".
 */
export class CurrentInstanceView {
	#topic = $state.raw<TopicHandle<CurrentInstance> | undefined>();
	#overdue = $state(false);

	/** The instance and its players; no instance until the topic has delivered. */
	get instance(): CurrentInstance {
		return this.#topic?.value ?? NO_INSTANCE;
	}

	/** The topic has delivered: `instance` is the server's state. */
	get loaded(): boolean {
		return this.#topic?.value !== undefined;
	}

	/** Without the topic for a while, from the start or since the connection was lost: `instance` is not known to be current. */
	get waiting(): boolean {
		return this.#overdue && this.#topic?.status !== 'closed';
	}

	/** Follows the account's topic until the returned function is called; call it from an effect. */
	follow(account: string): () => void {
		const topic = currentInstanceTopic(account);
		this.#topic = topic;
		this.#overdue = false;
		let timer: ReturnType<typeof setTimeout> | undefined;
		// Untracked: listen reads the topic's runes at once, and an effect that calls this would follow
		// again, with a new subscription, on every delta.
		untrack(() =>
			topic.listen((_, status) => {
				if (status === 'connecting') {
					// Each failed retry is part of the same wait.
					timer ??= setTimeout(() => {
						if (this.#topic === topic) this.#overdue = true;
					}, CURRENT_INSTANCE_WAIT_MS);
					return;
				}
				clearTimeout(timer);
				timer = undefined;
				this.#overdue = false;
			})
		);
		return () => {
			clearTimeout(timer);
			topic.release();
			if (this.#topic === topic) {
				this.#topic = undefined;
				this.#overdue = false;
			}
		};
	}
}
