import { m } from '#lib/paraglide/messages.js';

// The names the original's filters give the game log's and the feed's row types. Each is read when
// it is shown, so it follows the language.

export const GAME_LOG_TYPE_LABELS: Record<string, string> = {
	get Location() { return m.view_game_log_filters_Location(); },
	get OnPlayerJoined() { return m.view_game_log_filters_OnPlayerJoined(); },
	get OnPlayerLeft() { return m.view_game_log_filters_OnPlayerLeft(); },
	get PortalSpawn() { return m.view_game_log_filters_PortalSpawn(); },
	get VideoPlay() { return m.view_game_log_filters_VideoPlay(); },
	get Event() { return m.view_game_log_filters_Event(); },
	get External() { return m.view_game_log_filters_External(); },
	get StringLoad() { return m.view_game_log_filters_StringLoad(); },
	get ImageLoad() { return m.view_game_log_filters_ImageLoad(); }
};

export const FEED_TYPE_LABELS: Record<string, string> = {
	get GPS() { return m.view_feed_filters_GPS(); },
	get Online() { return m.view_feed_filters_Online(); },
	get Offline() { return m.view_feed_filters_Offline(); },
	get Status() { return m.view_feed_filters_Status(); },
	get Avatar() { return m.view_feed_filters_Avatar(); },
	get Bio() { return m.view_feed_filters_Bio(); }
};
