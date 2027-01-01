import { subscribeTopic, type TopicHandle } from '#lib/api/topics.svelte.js';
import { GAME_LOG_TOPIC, gameLogCodec, type GameLogState } from '#lib/live/topics/game-log.js';

/** The account's newest game log rows, and the video that plays, as the server keeps them: shared, so every holder reads one subscription. Release when done. */
export function gameLogTopic(account: string): TopicHandle<GameLogState> {
	return subscribeTopic(GAME_LOG_TOPIC, account, gameLogCodec);
}
