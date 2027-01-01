import { beforeEach, describe, expect, test, vi } from 'vitest';

const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const { runSidebarAction, sidebarActionDone } = await import('../people/sidebar-actions.js');

// The Friends and Groups panels say how a context-menu action went with the app's toast, as the
// original's FriendsSidebar and GroupsSidebar do.
describe("the sidebar panels' action toasts", () => {
	beforeEach(() => {
		toast.success.mockReset();
		toast.error.mockReset();
	});

	test("each action's success says the original's words", () => {
		expect(sidebarActionDone('status')).toBe('Status updated');
		expect(sidebarActionDone('requestInvite')).toBe('Request invite sent');
		expect(sidebarActionDone('invite')).toBe('Invite sent');
		expect(sidebarActionDone('selfInvite')).toBe('Self invite sent');
		expect(sidebarActionDone('boop')).toBe('Boop sent');
	});

	test('a done action is a success toast and no error', async () => {
		const work = vi.fn(async () => {});
		expect(await runSidebarAction('selfInvite', work)).toBe(true);

		expect(work).toHaveBeenCalledTimes(1);
		expect(toast.success).toHaveBeenCalledExactlyOnceWith('Self invite sent');
		expect(toast.error).not.toHaveBeenCalled();
	});

	test('a failed action is an error toast with why, and no success', async () => {
		const ok = await runSidebarAction('status', async () => {
			throw new Error('Not allowed');
		});

		expect(ok).toBe(false);
		expect(toast.error).toHaveBeenCalledExactlyOnceWith('Not allowed');
		expect(toast.success).not.toHaveBeenCalled();
	});
});
