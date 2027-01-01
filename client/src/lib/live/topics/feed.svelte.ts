import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import type { FeedEntry } from '#lib/api/types.js';
import { FEED_TOPIC, feedCodec } from '#lib/live/topics/feed.js';

/** The account's newest feed rows as the server keeps them: shared, so every holder reads one subscription. Release when done. */
export function feedTopic(account: string): TopicHandle<FeedEntry[]> {
	return subscribeTopic(FEED_TOPIC, account, feedCodec);
}
