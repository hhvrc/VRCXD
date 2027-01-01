// The original's disableGameLogDialog: while VRChat runs the option is refused ("VRChat needs to be
// closed"), turning the game log off asks first, and turning it back on needs no question. With
// the game log off the game counts as not running, so turning it on again is never refused.
export type GameLogSwitchAction = 'refuse' | 'confirm' | 'save';

export function gameLogSwitchAction(gameLogDisabled: boolean, gameRunning: boolean): GameLogSwitchAction {
	if (gameRunning) return 'refuse';
	return gameLogDisabled ? 'save' : 'confirm';
}
