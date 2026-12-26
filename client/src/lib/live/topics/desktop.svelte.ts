import { subscribeTopic, type TopicStatus } from '#lib/api/topics.svelte.js';
import { desktopCodec, NO_DESKTOP, type DesktopState, type AgentCapability } from './desktop.js';

/** The desktop app the game runs next to: the page reaches VRChat through it. */
export const desktop = $state<DesktopState>({ ...NO_DESKTOP });

/** Whether the account's PC is connected and its agent does this. */
export const agentCan = (capability: AgentCapability): boolean => desktop.connected && desktop.capabilities.includes(capability);

export const desktopStream = $state<{ status: TopicStatus }>({ status: 'connecting' });

export function followDesktop(owner: string, gameChanged: () => void) {
	const topic = subscribeTopic('desktop', owner, desktopCodec);
	let previous: DesktopState | undefined;
	let released = false;
	topic.listen((state, status) => {
		if (released) return;
		desktopStream.status = status;
		const next = status === 'live' ? state : undefined;
		Object.assign(desktop, next ?? NO_DESKTOP);
		if (previous && next && (previous.clientId !== next.clientId || previous.connected !== next.connected || previous.gameRunning !== next.gameRunning)) gameChanged();
		previous = next;
	});
	return () => {
		released = true;
		topic.release();
		desktopStream.status = 'connecting';
		Object.assign(desktop, NO_DESKTOP);
	};
}
