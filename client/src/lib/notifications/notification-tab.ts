// The first tab for each account plays its notifications. Releasing the lock
// also unsubscribes the old account before the next tab takes over.
export function listenInOneTab(owner: string, subscribe: () => () => void) {
	const name = 'vrcx-noty:' + owner;
	if (!navigator.locks) return electTab(name, subscribe);
	const controller = new AbortController();
	const { signal } = controller;
	void navigator.locks.request(name, { signal }, async () => {
		if (signal.aborted) return;
		const stop = subscribe();
		await new Promise<void>((resolve) => signal.addEventListener('abort', () => {
			stop();
			resolve();
		}, { once: true }));
	}).catch((error) => {
		if (!signal.aborted) console.error('Notification lock failed', error);
	});
	return () => controller.abort();
}

// HTTP installations may have BroadcastChannel but no Web Locks. Announce
// peers and expire a crashed leader even if it never sent a goodbye.
function electTab(name: string, subscribe: () => () => void) {
	if (typeof BroadcastChannel === 'undefined') return subscribe();
	const channel = new BroadcastChannel(name);
	const id = Date.now() + '-' + Math.random();
	const peers = new Map<string, number>();
	let stop: (() => void) | undefined;
	const update = () => {
		for (const [peer, at] of peers) if (Date.now() - at > 90_000) peers.delete(peer);
		if ([...peers.keys()].some((peer) => peer < id)) {
			stop?.();
			stop = undefined;
		} else stop ??= subscribe();
	};
	channel.onmessage = ({ data }) => {
		if (data.bye) peers.delete(data.id);
		else {
			peers.set(data.id, Date.now());
			if (data.hello) channel.postMessage({ id });
		}
		update();
	};
	channel.postMessage({ id, hello: true });
	const initial = setTimeout(update, 100);
	const heartbeat = setInterval(() => { channel.postMessage({ id }); update(); }, 30_000);
	return () => {
		clearTimeout(initial);
		clearInterval(heartbeat);
		stop?.();
		channel.postMessage({ id, bye: true });
		channel.close();
	};
}
