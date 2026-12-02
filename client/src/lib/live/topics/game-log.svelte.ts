import type { GameLogRow } from '#lib/activity/game-log-sessions.js';
import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import { GAME_LOG_TOPIC, gameLogCodec } from '#lib/live/topics/game-log.js';

/** The account's newest game log rows as the server keeps them: shared, so every holder reads one subscription. Release when done. */
export function gameLogTopic(account: string): TopicHandle<GameLogRow[]> {
	return subscribeTopic(GAME_LOG_TOPIC, account, gameLogCodec);
}
