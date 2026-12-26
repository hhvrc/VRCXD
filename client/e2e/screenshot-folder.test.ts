import { control, expect, test, waitForSidebar } from './fixtures';

// The Screenshot Manager's folder (Tools, Screenshot Metadata; upstream 3db59411 and 0dfb3344) on
// the browser's own file handles. The folder picker cannot be driven, so it is replaced by one that
// hands back a folder of the origin's private file system, which gives real directory and file
// handles; the pictures in it are PNGs drawn on a canvas, plus one file that is not a PNG at all.
const PHOTOS = [
	'2026-11/VRChat_2026-11-30_20-00-00.000_1920x1080.png',
	'2026-12/VRChat_2026-12-01_20-00-00.000_1920x1080.png',
	'2026-12/VRChat_2026-12-01_21-00-00.000_1920x1080.png',
	'2026-12/VRChat_2026-12-01_22-00-00.000_1920x1080.png',
	'Stickers/sticker_e2e.png'
];
const BROKEN = '2026-12/VRChat_2026-12-01_21-00-00.000_1920x1080.png';
const base = (path: string) => path.slice(path.lastIndexOf('/') + 1).replace(/\.png$/, '');

test.beforeEach(async ({ page }) => {
	await page.addInitScript(() => {
		// The first-visit welcome would lie over the page.
		localStorage.setItem('VRCX_onboarding_welcome_seen', 'true');
		(window as unknown as { showDirectoryPicker: () => Promise<FileSystemDirectoryHandle> }).showDirectoryPicker = async () =>
			(await navigator.storage.getDirectory()).getDirectoryHandle('VRChat', { create: true });
	});
	await page.goto('/tools/screenshot-metadata');
	await waitForSidebar(page);
	// Written in order, so the last of each kind is its newest.
	await page.evaluate(
		async ({ photos, broken }) => {
			const root = await navigator.storage.getDirectory();
			await root.removeEntry('VRChat', { recursive: true }).catch(() => undefined);
			const folder = await root.getDirectoryHandle('VRChat', { create: true });
			for (const [i, path] of photos.entries()) {
				const [dir, name] = path.split('/');
				const file = await (await folder.getDirectoryHandle(dir, { create: true })).getFileHandle(name, { create: true });
				let bytes: Blob;
				if (path === broken) bytes = new Blob(['not a picture']);
				else {
					const canvas = document.createElement('canvas');
					canvas.width = 64;
					canvas.height = 36;
					const context = canvas.getContext('2d')!;
					context.fillStyle = `hsl(${i * 60} 80% 50%)`;
					context.fillRect(0, 0, 64, 36);
					bytes = await new Promise<Blob>((resolve) => canvas.toBlob((blob) => resolve(blob!), 'image/png'));
				}
				const writable = await file.createWritable();
				await writable.write(bytes);
				await writable.close();
				await new Promise((resolve) => setTimeout(resolve, 20));
			}
		},
		{ photos: PHOTOS, broken: BROKEN }
	);
});

test('PC Photos works without a directory picker and uses metadata pages for search', async ({ page }) => {
	await page.addInitScript(() => Reflect.deleteProperty(window, 'showDirectoryPicker'));
	const statusReads: string[] = [];
	page.on('request', (request) => {
		if (new URL(request.url()).pathname.endsWith('/desktop')) statusReads.push(request.url());
	});
	await control('/desktop/connect');
	try {
		const png = await page.evaluate(async (path) => {
			const [dir, name] = path.split('/');
			const root = await (await navigator.storage.getDirectory()).getDirectoryHandle('VRChat');
			const file = await (await (await root.getDirectoryHandle(dir)).getFileHandle(name)).getFile();
			return Array.from(new Uint8Array(await file.arrayBuffer()));
		}, PHOTOS[0]);
		const files = [PHOTOS[0], PHOTOS[1]].map((path, i) => ({ path, size: png.length, modifiedMs: i + 1 }));
		const reads: string[] = [];
		await page.route('**/1/accounts/*/agent/photos', (route) => {
			const body = route.request().postDataJSON();
			if (body.relativePath) {
				reads.push(body.relativePath);
				return route.fulfill({ json: { data: Buffer.from(png).toString('base64'), size: png.length } });
			}
			const file = files[body.after ? 1 : 0];
			return route.fulfill({ json: {
				files: [{ ...file, metadata: body.metadataOnly ? Buffer.from(png).toString('base64') : undefined }],
				more: !body.after
			} });
		});
		await page.reload();
		const main = page.getByRole('main');
		await main.getByRole('button', { name: 'PC Photos' }).click();
		await expect(main.getByText(base(PHOTOS[1]), { exact: true })).toBeVisible();
		expect(reads).toEqual([PHOTOS[1]]);
		const searched = page.waitForRequest((r) => r.url().endsWith('/agent/photos') && r.postDataJSON().metadataOnly && !!r.postDataJSON().after);
		await main.getByPlaceholder('Search', { exact: true }).fill('NoSuchPlayer');
		await searched;
		await expect(main.getByText('No results found', { exact: true })).toBeVisible();
		expect(reads).toEqual([PHOTOS[1]]);
		expect(statusReads).toEqual([]);
	} finally {
		await control('/desktop/disconnect');
	}
	await expect(page.getByRole('main').getByRole('button', { name: 'PC Photos' })).toHaveCount(0);
	await expect(page.getByRole('main').getByPlaceholder('Search', { exact: true })).toBeDisabled();
});

test('upstream #529 #536 #1527 the picked folder is walked by file and by folder, in detail and in the grid', async ({ page }) => {
	const main = page.getByRole('main');
	await main.getByRole('button', { name: 'Photos Folder' }).click();
	await expect(page.getByText('5 pictures in VRChat')).toBeVisible();

	// Last Screenshot opens the newest photo, not the newer sticker.
	await main.getByRole('button', { name: 'Last Screenshot' }).click();
	await expect(main.getByText(base(PHOTOS[3]), { exact: true })).toBeVisible();
	await expect(main.getByText('2026-12', { exact: true })).toBeVisible();

	// Back past the file that cannot be read, to the one before it (upstream 0dfb3344).
	await page.keyboard.press('Alt+ArrowLeft');
	await expect(main.getByText(base(PHOTOS[1]), { exact: true })).toBeVisible();
	// On into the folder before, at its edge.
	await page.keyboard.press('Alt+ArrowLeft');
	await expect(main.getByText(base(PHOTOS[0]), { exact: true })).toBeVisible();
	await expect(main.getByText('2026-11', { exact: true })).toBeVisible();
	await expect(main.getByRole('button', { name: 'Previous folder' })).toBeDisabled();

	// The grid shows the folder of the picture, a thumbnail per readable file and the broken icon for the other.
	await main.getByRole('button', { name: 'Next folder' }).click();
	await expect(main.getByText(base(PHOTOS[1]), { exact: true })).toBeVisible();
	await main.getByRole('radio', { name: 'Grid view' }).click();
	const tiles = main.locator('[data-path]');
	await expect(tiles).toHaveCount(3);
	await expect(tiles.nth(0).getByRole('img')).toHaveAttribute('src', /^blob:/);
	await expect(tiles.nth(2).getByRole('img')).toHaveAttribute('src', /^blob:/);
	await expect(main.locator(`[data-path="${BROKEN}"] img`)).toHaveCount(0);
	await expect(main.locator(`[data-path="${BROKEN}"] svg`)).toBeVisible();

	// The folder buttons walk the grid from folder to folder.
	await main.getByRole('button', { name: 'Previous folder' }).click();
	await expect(tiles).toHaveCount(1);
	await expect(tiles.first()).toHaveAttribute('data-path', PHOTOS[0]);
	await main.getByRole('button', { name: 'Next folder' }).click();
	await expect(tiles).toHaveCount(3);

	// A tile opens its picture in the detail view.
	await tiles.nth(2).click();
	await expect(main.getByText(base(PHOTOS[3]), { exact: true })).toBeVisible();
	await expect(tiles).toHaveCount(0);

	// The kind switch opens the newest of that kind.
	await main.getByRole('radio', { name: 'Stickers' }).click();
	await expect(main.getByText('sticker_e2e', { exact: true })).toBeVisible();
	await expect(main.getByRole('radio', { name: 'Stickers' })).toBeChecked();
});

test('the folder is remembered, and the newest photo opens on the next visit', async ({ page }) => {
	const main = page.getByRole('main');
	await main.getByRole('button', { name: 'Photos Folder' }).click();
	await expect(page.getByText('5 pictures in VRChat')).toBeVisible();
	await page.reload();
	await expect(main.getByRole('button', { name: 'VRChat', exact: true })).toBeVisible();
	await expect(main.getByText(base(PHOTOS[3]), { exact: true })).toBeVisible();
});

test('upstream #728 Last Screenshot finishes when the selected folder has no photos', async ({ page }) => {
	await page.evaluate(async () => {
		const root = await navigator.storage.getDirectory();
		await root.removeEntry('VRChat', { recursive: true });
		const folder = await root.getDirectoryHandle('VRChat', { create: true });
		await folder.getDirectoryHandle('2026-12', { create: true });
	});
	const main = page.getByRole('main');
	await main.getByRole('button', { name: 'Last Screenshot' }).click();
	await expect(page.getByText('No images found', { exact: true })).toBeVisible();
	await expect(main.getByRole('button', { name: 'Last Screenshot' })).toBeEnabled();
});

// Looking at a picture's metadata meant browsing for the file every time.
test('upstream #490 #536 #842 a picture dropped on the page is shown with its world, author and players', async ({ page }) => {
	const main = page.getByRole('main');
	const data = await page.evaluateHandle(async () => {
		const canvas = document.createElement('canvas');
		canvas.width = 64;
		canvas.height = 36;
		canvas.getContext('2d')!.fillRect(0, 0, 64, 36);
		const png = new Uint8Array(await (await new Promise<Blob>((resolve) => canvas.toBlob((b) => resolve(b!), 'image/png'))).arrayBuffer());
		const json = JSON.stringify({
			application: 'VRCX',
			version: 1,
			author: { id: 'usr_e2e_author', displayName: 'E2E Photographer' },
			world: { id: 'wrld_e2e_lobby', name: 'E2E Lobby', instanceId: 'wrld_e2e_lobby:1001' },
			players: [{ id: 'usr_e2e_sitter', displayName: 'E2E Sitter' }]
		});
		// An iTXt chunk after the header; neither this reader nor the browser needs its CRC.
		const text = new TextEncoder().encode(`Description\0\0\0\0\0${json}`);
		const chunk = new Uint8Array(12 + text.length);
		new DataView(chunk.buffer).setUint32(0, text.length);
		chunk.set(new TextEncoder().encode('iTXt'), 4);
		chunk.set(text, 8);
		const transfer = new DataTransfer();
		transfer.items.add(new File([png.slice(0, 33), chunk, png.slice(33)], 'e2e-dropped.png', { type: 'image/png' }));
		return transfer;
	});
	await main.getByRole('region', { name: 'Screenshot' }).dispatchEvent('drop', { dataTransfer: data });

	await expect(main.getByRole('img', { name: 'e2e-dropped' })).toBeVisible();
	await expect(main.getByText('E2E Photographer')).toBeVisible();
	await expect(main.getByText('E2E Sitter')).toBeVisible();
	await expect(main.getByText('E2E Lobby').first()).toBeVisible();
});
