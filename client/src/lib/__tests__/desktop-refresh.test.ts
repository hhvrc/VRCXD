import { expect, test, vi } from 'vitest';
import { create } from '@bufbuild/protobuf';
import { DesktopStateSchema } from '../gen/vrcx_live_pb.js';
import type { TopicListener } from '../api/topics.svelte.js';
import { desktopCodec, desktopFrom, type DesktopState } from '../live/topics/desktop.js';
import { agentCan, desktop, desktopStream, followDesktop } from '../agent/desktop.svelte.js';

const handles = vi.hoisted(() => new Map<string, TopicListener<DesktopState>>());
vi.mock('../api/topics.svelte.js', () => ({
	subscribeTopic: (topic: string, owner: string) => ({
		listen(listener: TopicListener<DesktopState>) {
			expect(topic).toBe('desktop');
			handles.set(owner, listener);
			listener(undefined, 'connecting');
		},
		release() { handles.delete(owner); }
	})
}));

const pc = desktopFrom({ connected: true, gameRunning: true, clientName: 'PC', capabilities: ['launch'], lastLaunchArguments: '--fps=90' });

test('switching accounts and disconnecting clear launch controls even if the old stream sends a late message', () => {
	const changed = vi.fn();
	const leave = followDesktop('usr_me', changed);
	const old = handles.get('usr_me')!;
	old(pc, 'live');
	expect(agentCan('launch')).toBe(true);
	leave();
	const stop = followDesktop('usr_next', changed);
	old(pc, 'live');
	expect(desktop.connected).toBe(false);
	expect(desktop.lastLaunchArguments).toBe('');
	const next = handles.get('usr_next')!;
	next({ ...pc, clientName: 'New' }, 'live');
	old(undefined, 'closed');
	expect(desktop.clientName).toBe('New');
	next(pc, 'connecting');
	expect(agentCan('launch')).toBe(false);
	next(pc, 'closed');
	expect(desktopStream.status).toBe('closed');
	expect(desktop.clientName).toBe('');
	stop();
	expect(handles.size).toBe(0);
});

test('only a change to PC, game or connection state triggers the sidebar profile refresh', () => {
	const changed = vi.fn();
	const stop = followDesktop('usr_me', changed);
	const send = handles.get('usr_me')!;
	send(pc, 'live');
	send({ ...pc, hmdAfk: true }, 'live');
	expect(changed).not.toHaveBeenCalled();
	send({ ...pc, clientId: 'new' }, 'live');
	expect(desktop.clientId).toBe('new');
	send({ ...pc, clientId: 'new', gameRunning: false }, 'live');
	send(desktopFrom({ connected: false, gameRunning: false }), 'live');
	expect(changed).toHaveBeenCalledTimes(3);
	stop();
});

test('desktop snapshots and deltas replace launch arguments, folders and game times', () => {
	const value = create(DesktopStateSchema, {
		connected: true, gameRunning: true, folders: { photos: 'p' }, gameStartedAt: 'start',
		lastLaunchArguments: '--fps=90 --profile=2 --no-vr', capabilities: ['launch', 'ipc_listening']
	});
	const snapshot = desktopCodec.snapshot({ case: 'desktop', value })!;
	expect(snapshot.lastLaunchArguments).toBe('--fps=90 --profile=2 --no-vr');
	expect(snapshot.folders?.photos).toBe('p');
	const stopped = desktopCodec.delta(snapshot, { case: 'desktop', value: create(DesktopStateSchema, { lastGameStoppedAt: 'end' }) });
	expect(stopped).toMatchObject({ connected: false, gameStartedAt: null, lastGameStoppedAt: 'end', lastLaunchArguments: '', folders: null, capabilities: [] });
	expect(desktopCodec.delta(snapshot, { case: undefined })).toBeUndefined();
});
