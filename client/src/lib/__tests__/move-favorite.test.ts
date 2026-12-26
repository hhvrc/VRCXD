import { beforeEach, describe, expect, test, vi } from 'vitest';

const { send } = vi.hoisted(() => ({ send: { post: vi.fn(), delete: vi.fn() } }));
vi.mock('#lib/api/client.js', () => ({ api: send }));
const { moveFavorite, moveTargets } = await import('../favorites/move-favorite.js');

const from = { type: 'world', name: 'worlds1' };
const to = { type: 'vrcPlusWorld', name: 'vrcPlusWorlds1' };

describe('upstream #1982 moving a favorite to another group', () => {
	beforeEach(() => {
		send.post.mockReset().mockResolvedValue({});
		send.delete.mockReset().mockResolvedValue({});
	});

	test('every other group is offered', () => {
		expect(moveTargets([from, to], from)).toEqual([to]);
	});

	test('removes it and adds it to the group picked', async () => {
		await moveFavorite('/favorites', 'wrld_1', from, to);
		expect(send.delete).toHaveBeenCalledWith('/favorites/wrld_1');
		expect(send.post.mock.calls).toEqual([['/favorites', { type: 'vrcPlusWorld', targetId: 'wrld_1', group: 'vrcPlusWorlds1' }]]);
	});

	test('a refused add puts it back and says why', async () => {
		send.post.mockRejectedValueOnce(new Error('full'));
		await expect(moveFavorite('/favorites', 'wrld_1', from, to)).rejects.toThrow('full');
		expect(send.post.mock.calls[1]).toEqual(['/favorites', { type: 'world', targetId: 'wrld_1', group: 'worlds1' }]);
	});

	test('a refused remove adds nothing', async () => {
		send.delete.mockRejectedValueOnce(new Error('no'));
		await expect(moveFavorite('/favorites', 'wrld_1', from, to)).rejects.toThrow('no');
		expect(send.post).not.toHaveBeenCalled();
	});
});
