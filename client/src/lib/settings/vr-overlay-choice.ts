// Which VR notification switches the PC's operating system gets. The original's VrTab labels the
// XSOverlay switch "WayVR Notifications" on Linux (the same xsNotifications setting, the same
// message) and has no OVR Toolkit switches there, as OVR Toolkit is a Windows program.
export function vrOverlayChoice(os: string | null): { xsOverlayWayVr: boolean; ovrToolkit: boolean } {
	const linux = os === 'linux';
	return { xsOverlayWayVr: linux, ovrToolkit: !linux };
}
