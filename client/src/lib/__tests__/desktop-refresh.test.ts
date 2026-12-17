import { beforeEach, expect, test, vi } from 'vitest';
import { clearDesktop, desktop, refreshDesktop, type DesktopStatus } from '../agent/desktop.svelte.js';
import { vrchatAuth } from '../api/vrchat-auth.svelte.js';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
vi.mock('#lib/api/client.js', async () => ({ api: { get }, accountPath: (await import('./helpers/mocks.js')).accountPath }));

const pc = { connected: true, gameRunning: true, clientName: 'PC', capabilities: ['launch'], lastLaunchArguments: 'args', gameStartedAt: 'start', folders: { photos: 'p' } };
beforeEach(() => {
	get.mockReset();
	vrchatAuth.ownerUserId = 'usr_me';
	clearDesktop();
});

test.each([true, false])('an old account cannot replace or clear a newer PC (failure %s)', async (failure) => {
	get.mockResolvedValueOnce(pc);
	await refreshDesktop();
	const pending = Promise.withResolvers<DesktopStatus>();
	get.mockReturnValueOnce(pending.promise).mockResolvedValueOnce({ ...pc, clientName: 'New' });
	const old = refreshDesktop();
	vrchatAuth.ownerUserId = 'usr_next';
	const next = refreshDesktop();
	expect(desktop).toMatchObject({ clientName: '', capabilities: [], gameStartedAt: null, lastLaunchArguments: '', folders: null });
	await next;
	if (failure) pending.reject(new Error('late'));
	else pending.resolve({ connected: false, gameRunning: false });
	await old;
	expect(desktop).toMatchObject({ ...pc, clientName: 'New' });
});

test('a burst shares a trailing read and disconnect invalidates a pending response', async () => {
	get.mockResolvedValueOnce({ connected: false, gameRunning: false }).mockResolvedValueOnce(pc);
	await Promise.all([refreshDesktop(), refreshDesktop(), refreshDesktop()]);
	expect(get).toHaveBeenCalledTimes(2);
	expect(desktop.clientName).toBe('PC');
	get.mockResolvedValueOnce(pc);
	const pending = refreshDesktop();
	clearDesktop();
	await pending;
	expect(desktop.connected).toBe(false);
	expect(desktop.folders).toBeNull();
});
