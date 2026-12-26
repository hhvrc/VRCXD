import { expect, test, vi } from 'vitest';
import { AgentPhotos } from '../agent/photos.js';

const auth = vi.hoisted(() => ({ ownerUserId: 'usr_a' }));
const post = vi.hoisted(() => vi.fn());
vi.mock('../api/vrchat-auth.svelte.js', () => ({ vrchatAuth: auth }));
vi.mock('../api/client.js', async () => ({ api: { post }, accountPath: (await import('./helpers/mocks.js')).accountPath }));

test('photo reads use the captured account and version, and stop on account change', async () => {
	const library = new AgentPhotos();
	post.mockResolvedValueOnce({ files: [{ path: 'date/photo.png', modifiedMs: 42, size: 4 }], more: false });
	const [entry] = await library.list();
	post.mockResolvedValueOnce({ data: 'AQI=', size: 4 }).mockResolvedValueOnce({ data: 'AwQ=', size: 4 });
	const file = await entry.handle.getFile();
	expect(new Uint8Array(await file.arrayBuffer())).toEqual(new Uint8Array([1, 2, 3, 4]));
	expect(post).toHaveBeenLastCalledWith('/1/accounts/usr_a/agent/photos', { relativePath: 'date/photo.png', offset: 2, modifiedMs: 42 });
	const slow = Promise.withResolvers<unknown>();
	post.mockReturnValueOnce(slow.promise);
	const stale = entry.handle.getFile();
	auth.ownerUserId = 'usr_b';
	slow.resolve({ data: 'AQI=', size: 4 });
	await expect(stale).rejects.toMatchObject({ name: 'AbortError' });
	expect(post).toHaveBeenCalledTimes(4);
});
