// The original's NotificationPositionDialog: a radio button at each place the SteamVR overlay's
// notifications can stack, in the order the dialog lays them out.
export const NOTIFICATION_POSITIONS = [
	{ value: 'topLeft', class: 'top-[20%] left-[10%]' },
	{ value: 'top', class: 'top-[20%] left-1/2' },
	{ value: 'topRight', class: 'top-[20%] left-[90%]' },
	{ value: 'centerLeft', class: 'top-1/2 left-[10%]' },
	{ value: 'center', class: 'top-1/2 left-1/2' },
	{ value: 'centerRight', class: 'top-1/2 left-[90%]' },
	{ value: 'bottomLeft', class: 'top-[80%] left-[10%]' },
	{ value: 'bottom', class: 'top-[80%] left-1/2' },
	{ value: 'bottomRight', class: 'top-[80%] left-[90%]' }
] as const;

// The radio that shows a stored position as selected. The default, like the original's, is
// Noty's 'topCenter', which the dialog has no radio for, so the original shows nothing selected
// until one is picked. The agent's overlay draws 'topCenter' where it draws 'top' and
// 'bottomCenter' where it draws 'bottom', so those radios stand for them here. Only what is shown
// changes: picking a radio still stores its own value.
export function positionRadio(stored: string): string {
	if (stored === 'topCenter') return 'top';
	if (stored === 'bottomCenter') return 'bottom';
	return stored;
}
