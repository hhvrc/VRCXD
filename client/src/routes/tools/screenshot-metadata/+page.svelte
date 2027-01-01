<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { Latest } from '#lib/helpers/latest.js';
	import { goto } from '$app/navigation';
	import { AgentPhotos } from '#lib/agent/photos.js';
	import { agentCan, desktop } from '#lib/agent/desktop.svelte.js';
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { downloadBlob } from '#lib/helpers/download.js';
	import ArrowLeft from '@lucide/svelte/icons/arrow-left';
	import ArrowRight from '@lucide/svelte/icons/arrow-right';
	import Camera from '@lucide/svelte/icons/camera';
	import ChevronLeft from '@lucide/svelte/icons/chevron-left';
	import ChevronRight from '@lucide/svelte/icons/chevron-right';
	import ChevronsLeft from '@lucide/svelte/icons/chevrons-left';
	import ChevronsRight from '@lucide/svelte/icons/chevrons-right';
	import Copy from '@lucide/svelte/icons/copy';
	import FolderOpen from '@lucide/svelte/icons/folder-open';
	import FolderSearch from '@lucide/svelte/icons/folder-search';
	import ImageIcon from '@lucide/svelte/icons/image';
	import LayoutGrid from '@lucide/svelte/icons/layout-grid';
	import List from '@lucide/svelte/icons/list';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import Upload from '@lucide/svelte/icons/upload';
	import Users from '@lucide/svelte/icons/users';
	import { api, ApiError } from '#lib/api/client.js';
	import { NONE, formatDateFilter } from '#lib/helpers/format.js';
	import Location from '#lib/components/instance/location.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import ScreenshotGrid from '#lib/components/tools/screenshot-grid.svelte';
	import { loadHandle, saveHandle } from '#lib/content/handle-store.js';
	import { fitImage } from '#lib/content/image-upload.js';
	import { imageViewer } from '#lib/content/image-viewer.svelte.js';
	import {
		carouselNeighbours,
		deleteTextMetadata,
		filesInFolder,
		firstReadable,
		folderName,
		folderOf,
		friendBadge,
		getScreenshotMetadata,
		IMAGE_KINDS,
		imageKind,
		INVALID_FILE,
		newestOfKind,
		readResolution,
		screenshotDate,
		searchMatch,
		SEARCH_TYPES,
		type ImageKind,
		type Neighbours,
		type ScreenshotMetadata,
		type SearchType
	} from '#lib/content/screenshot-metadata.js';
	import { MetadataCache, nextSort, searchRows, sortRows, type RowSort, type SearchRow } from '#lib/content/screenshot-search.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { lookupUser } from '#lib/people/user-lookup.js';
	import { vrchatAuth, ownPath } from '#lib/api/vrchat-auth.svelte.js';

	// The original's Screenshot Manager (Tools/ScreenshotMetadata.vue) for the browser: a PNG opened
	// with Browse or dropped here shows its VRChat and VRCX metadata. Picking the VRChat Photos folder
	// (remembered by this browser) adds what the original does with the disk: the last screenshot,
	// previous/next through the folder, and searching every picture by player or world. Delete
	// Metadata rewrites the file in place when the browser was given it as a file, else saves a copy.
	// Upstream 3db59411's folder walking, grid and Photos/Prints/Stickers/Emoji switch work on that
	// picked folder too: the original reads the disk, a browser only what it was given.

	type Entry = { path: string; handle: FileSystemFileHandle } | { path: string; modifiedMs: number; handle: Pick<FileSystemFileHandle, 'name' | 'getFile'> };
	type Shown = {
		path: string;
		name: string;
		url: string;
		file: File;
		handle?: FileSystemFileHandle;
		metadata: ScreenshotMetadata;
		resolution: string;
		dateTime: number;
	};
	type Row = SearchRow;

	const FOLDER_KEY = 'vrchat-photos';
	const isMac = typeof navigator !== 'undefined' && /mac/i.test(navigator.platform);
	const canPickFolder = typeof window !== 'undefined' && 'showDirectoryPicker' in window;

	let folder = $state<FileSystemDirectoryHandle | null>(null);
	let folderFiles = $state.raw<Entry[]>([]);
	let shown = $state<Shown | null>(null);
	let error = $state('');
	let search = $state('');
	let searchType = $state<SearchType>('Player Name');
	let searching = $state(false);
	let results = $state.raw<Row[]>([]);
	let resultIndex = $state<number | null>(null);
	let viewMode = $state<'detail' | 'grid' | 'table'>('detail');
	/** The list view the search results and Back go to: the last of grid and table picked (upstream's listViewMode). */
	let listViewMode = $state<'grid' | 'table'>('table');
	let sort = $state<RowSort>({ key: 'dateTime', asc: false });
	let supporter = $state(false);
	let uploading = $state(false);
	let fileInput: HTMLInputElement | undefined = $state();

	let cache = new MetadataCache();
	let remote = $state.raw<AgentPhotos | null>(null);
	let listing = $state(false);
	const libraryRun = new Latest();
	const displayRun = new Latest();

	function leaveLibrary() {
		libraryRun.cancel();
		displayRun.cancel();
		searchRun.cancel();
		remote?.close();
		remote = null;
		folder = null;
		listing = false;
		searching = false;
		folderFiles = [];
		cache = new MetadataCache();
		resetSearch();
		if (shown) URL.revokeObjectURL(shown.url);
		shown = null;
		error = '';
	}

	$effect(() => {
		const owner = vrchatAuth.ownerUserId;
		if (owner) return leaveLibrary;
	});

	let libraryPc: string | null = null;
	$effect(() => {
		if (remote && (!agentCan('photo_library') || libraryPc !== desktop.clientId)) leaveLibrary();
	});

	async function useAgent() {
		if (!agentCan('photo_library')) return;
		libraryPc = desktop.clientId;
		leaveLibrary();
		const current = libraryRun.start();
		const library = new AgentPhotos();
		remote = library;
		listing = true;
		try {
			const entries = await library.list();
			if (!current()) return;
			folderFiles = entries;
			await lastScreenshot();
		} catch (err) {
			if (current()) {
				leaveLibrary();
				toast.error(String(err));
			}
		} finally {
			if (current()) listing = false;
		}
	}

	const hasMatchColumn = $derived(searchType === 'Player Name' || searchType === 'Player ID');
	const sortedResults = $derived(sortRows(results, sort));

	const folderIndex = $derived(new Map(folderFiles.map((f) => [f.path, f])));
	const folderPaths = $derived(folderFiles.map((f) => f.path));
	const inFolder = $derived(!!shown && folderIndex.has(shown.path));
	const neighbours = $derived<Neighbours>(shown && inFolder ? carouselNeighbours(folderPaths, shown.path) : {});
	const currentFolderName = $derived(shown && inFolder ? folderName(shown.path, folder?.name ?? m.dialog_screenshot_metadata_agent()) : '');
	const currentFolderFiles = $derived(shown && inFolder ? filesInFolder(folderPaths, folderOf(shown.path)) : []);
	const currentKind = $derived<ImageKind>(shown && inFolder ? imageKind(shown.path) : 'Photos');
	const favorites = $derived(sidebarData.vipIds);
	const isSearchGrid = $derived(results.length > 0);
	const gridItems = $derived(isSearchGrid ? sortedResults.map((row) => ({ path: row.path, caption: [row.dateFormatted, row.world].filter(Boolean).join(' · ') })) : currentFolderFiles.map((path) => ({ path })));
	const KIND_LABELS: Record<ImageKind, () => string> = {
		Photos: () => m.dialog_screenshot_metadata_category_photos(),
		Prints: () => m.dialog_screenshot_metadata_category_prints(),
		Stickers: () => m.dialog_screenshot_metadata_category_stickers(),
		Emoji: () => m.dialog_screenshot_metadata_category_emoji()
	};

	async function listPngs(dir: FileSystemDirectoryHandle, prefix = ''): Promise<Entry[]> {
		const out: Entry[] = [];
		for await (const [name, handle] of (dir as unknown as { entries(): AsyncIterable<[string, FileSystemHandle]> }).entries()) {
			const path = prefix ? `${prefix}/${name}` : name;
			if (handle.kind === 'directory') out.push(...(await listPngs(handle as FileSystemDirectoryHandle, path)));
			else if (name.toLowerCase().endsWith('.png')) out.push({ path, handle: handle as FileSystemFileHandle });
		}
		return out;
	}

	async function useFolder(dir: FileSystemDirectoryHandle) {
		if (remote) leaveLibrary();
		const current = libraryRun.start();
		const files = await listPngs(dir);
		if (!current()) return;
		folder = dir;
		folderFiles = files.sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0));
	}

	async function pickFolder() {
		try {
			const dir = await (window as unknown as { showDirectoryPicker(o?: object): Promise<FileSystemDirectoryHandle> }).showDirectoryPicker({ id: FOLDER_KEY, mode: 'read' });
			await saveHandle(FOLDER_KEY, dir);
			await useFolder(dir);
			toast.success(`${folderFiles.length} pictures in ${dir.name}`);
		} catch (err) {
			if ((err as DOMException)?.name !== 'AbortError') toast.error(String(err));
		}
	}

	/** The remembered folder, asking the browser again when it needs to (only from a click). */
	async function ensureFolder(ask: boolean): Promise<boolean> {
		if (folder || remote) return true;
		const saved = await loadHandle<FileSystemDirectoryHandle>(FOLDER_KEY);
		if (remote) return ask;
		if (saved) {
			const handle = saved as unknown as { queryPermission(o: object): Promise<string>; requestPermission(o: object): Promise<string> };
			let state = await handle.queryPermission({ mode: 'read' });
			if (state === 'prompt' && ask) state = await handle.requestPermission({ mode: 'read' });
			if (remote) return ask;
			if (state === 'granted') {
				await useFolder(saved);
				return true;
			}
		}
		if (ask && canPickFolder) {
			await pickFolder();
			return !!folder;
		}
		return false;
	}

	const readEntry = (path: string, file: File) => cache.read(path, file);

	async function display(path: string, file: File, handle?: FileSystemFileHandle, fresh = true) {
		if (!file.name.toLowerCase().endsWith('.png')) {
			error = INVALID_FILE;
			return;
		}
		const current = displayRun.start();
		if (fresh) cache.forget(path);
		const read = await readEntry(path, file);
		if (!current()) return;
		if (shown) URL.revokeObjectURL(shown.url);
		shown = { path, name: file.name.replace(/\.png$/i, ''), url: URL.createObjectURL(file), file, handle, ...read };
		error = read.metadata.error ?? '';
	}

	async function displayEntry(entry: Entry, fresh = true) {
		const current = displayRun.start();
		try {
			const file = await entry.handle.getFile();
			if (current()) await display(entry.path, file, 'modifiedMs' in entry ? undefined : entry.handle, fresh);
		} catch (err) {
			if (current()) toast.error(String(err));
		}
	}

	/** As upstream's navigateCarousel, skip unreadable files. Reuse the file we
	 * checked so a step through PC Photos downloads the image only once. */
	async function navigateCarousel(target: keyof Neighbours, skipDirection: 'previousFilePath' | 'nextFilePath') {
		const current = displayRun.start();
		let selected: { entry: Entry; file: File } | undefined;
		await firstReadable(folderPaths, neighbours[target], skipDirection, async (path) => {
			const entry = folderIndex.get(path);
			if (!entry || !current()) return false;
			try {
				const file = await entry.handle.getFile();
				if (!current()) return false;
				cache.forget(path);
				if ((await readEntry(path, file)).metadata.error === INVALID_FILE) return false;
				selected = { entry, file };
				return true;
			} catch {
				return false;
			}
		});
		if (selected && current()) {
			const { entry, file } = selected;
			await display(entry.path, file, 'modifiedMs' in entry ? undefined : entry.handle, false);
		}
	}

	async function browse() {
		resetSearch();
		const picker = (window as unknown as { showOpenFilePicker?(o: object): Promise<FileSystemFileHandle[]> }).showOpenFilePicker;
		if (!picker) {
			fileInput?.click();
			return;
		}
		try {
			const [handle] = await picker.call(window, { id: FOLDER_KEY, types: [{ description: 'PNG Files', accept: { 'image/png': ['.png'] } }] });
			const file = await handle.getFile();
			const match = folderFiles.find((f) => f.handle.name === file.name);
			await display(match?.path ?? file.name, file, handle);
		} catch (err) {
			if ((err as DOMException)?.name !== 'AbortError') toast.error(String(err));
		}
	}

	/** Last Screenshot and the Photos/Prints/Stickers/Emoji switch: the newest picture of a kind in the folder. */
	async function openNewest(kind: ImageKind, ask = true) {
		if (!(await ensureFolder(ask))) return;
		const candidates: { path: string; time: number; entry: Entry }[] = [];
		for (const entry of folderFiles) {
			if (imageKind(entry.path) !== kind) continue;
			candidates.push({ path: entry.path, time: 'modifiedMs' in entry ? entry.modifiedMs : (await entry.handle.getFile()).lastModified, entry });
		}
		const newest = newestOfKind(candidates, kind);
		if (!newest) {
			if (ask) toast.info(m.dialog_screenshot_metadata_no_images());
			return;
		}
		const keepGrid = viewMode === 'grid';
		resetSearch();
		await displayEntry(newest.entry);
		if (keepGrid) setViewMode('grid');
	}

	const lastScreenshot = (ask = true) => openNewest('Photos', ask);

	function setViewMode(mode: string) {
		if (mode !== 'detail' && mode !== 'grid' && mode !== 'table') return;
		if (mode !== 'detail') listViewMode = mode;
		viewMode = mode;
	}

	async function selectGridItem(index: number) {
		if (isSearchGrid) return selectResult(index);
		const entry = folderIndex.get(currentFolderFiles[index]);
		if (!entry) return;
		viewMode = 'detail';
		await displayEntry(entry);
	}

	async function onDrop(event: DragEvent) {
		event.preventDefault();
		const item = event.dataTransfer?.items?.[0];
		if (!item) return;
		resetSearch();
		const getHandle = (item as unknown as { getAsFileSystemHandle?(): Promise<FileSystemHandle | null> }).getAsFileSystemHandle;
		const file = item.getAsFile();
		const handle = getHandle ? await getHandle.call(item) : null;
		if (handle && handle.kind === 'file') {
			const fromHandle = await (handle as FileSystemFileHandle).getFile();
			await display(folderFiles.find((f) => f.handle.name === fromHandle.name)?.path ?? fromHandle.name, fromHandle, handle as FileSystemFileHandle);
			return;
		}
		if (file) await display(file.name, file);
	}

	// Previous/next: through the search results while there are any, else the picture's folder and on
	// into the folder beside it at an edge (upstream 3db59411).
	async function step(delta: 1 | -1) {
		if (resultIndex !== null && sortedResults.length) {
			const next = (resultIndex + delta + sortedResults.length) % sortedResults.length;
			resultIndex = next;
			const entry = folderIndex.get(sortedResults[next].path);
			if (entry) await displayEntry(entry);
			return;
		}
		const direction = delta < 0 ? 'previousFilePath' : 'nextFilePath';
		await navigateCarousel(direction, direction);
	}

	function onKey(event: KeyboardEvent) {
		if (!event.altKey) return;
		if (event.key === 'ArrowLeft') {
			event.preventDefault();
			void step(-1);
		} else if (event.key === 'ArrowRight') {
			event.preventDefault();
			void step(1);
		}
	}

	function resetSearch() {
		searchRun.cancel();
		searching = false;
		search = '';
		results = [];
		resultIndex = null;
		viewMode = 'detail';
	}

	const searchRun = new Latest();
	function onSearchInput() {
		const current = searchRun.start();
		setTimeout(() => {
			if (!current()) return;
			void runSearch();
		}, 500);
	}

	async function runSearch() {
		const query = search.trim();
		if (query.length < 3) {
			results = [];
			resultIndex = null;
			viewMode = 'detail';
			if (!query.length && shown) error = shown.metadata.error ?? '';
			return;
		}
		if (!(await ensureFolder(true))) {
			error = 'Pick the VRChat Photos folder to search it.';
			return;
		}
		const current = searchRun.current();
		searching = true;
		try {
			const format = (dateTime: number) => dateTime ? formatDateFilter(new Date(dateTime).toISOString(), 'short') : NONE;
			const found = remote
				? await remote.search(query, searchType, format, current)
				: await searchRows(folderFiles.map((f) => ({ path: f.path, getFile: () => f.handle.getFile() })), query, searchType, cache, format);
			if (!current()) return;
			if (!found.length) {
				results = [];
				resultIndex = null;
				viewMode = 'detail';
				shown = null;
				error = m.dialog_screenshot_metadata_no_results();
				return;
			}
			results = found;
			resultIndex = 0;
			viewMode = listViewMode;
		} catch (err) {
			if (current()) toast.error(String(err));
		} finally {
			if (current()) searching = false;
		}
	}

	function toggleSort(key: keyof Row) {
		sort = nextSort(sort, key);
	}

	async function selectResult(index: number) {
		const row = sortedResults[index];
		const entry = row && folderIndex.get(row.path);
		if (!entry) return;
		resultIndex = index;
		viewMode = 'detail';
		await displayEntry(entry);
	}

	async function copyImage() {
		if (!shown) return;
		try {
			await navigator.clipboard.write([new ClipboardItem({ 'image/png': shown.file })]);
			toast.success(m.message_image_copied_to_clipboard());
		} catch (err) {
			toast.error(String(err));
		}
	}

	async function upload() {
		if (!shown || !vrchatAuth.ownerUserId) return;
		if (shown.file.size > 10_000_000) {
			toast.error('File is too large');
			return;
		}
		uploading = true;
		try {
			const form = new FormData();
			form.append('file', await fitImage(shown.file, false), 'blob');
			form.append('tag', 'gallery');
			await api.upload(ownPath('/gallery/files'), form);
			toast.success(m.message_gallery_uploaded());
		} catch (err) {
			toast.error(`Failed to upload gallery image: ${ApiError.from(err).message}`);
		} finally {
			uploading = false;
		}
	}

	type Writable = { write(d: BufferSource): Promise<void>; close(): Promise<void> };
	type WritableHandle = FileSystemFileHandle & { requestPermission?(o: object): Promise<string>; createWritable?(): Promise<Writable> };

	async function deleteMetadata() {
		if (!shown) return;
		const cleaned = deleteTextMetadata(new Uint8Array(await shown.file.arrayBuffer()));
		const handle = shown.handle as WritableHandle | undefined;
		try {
			if (handle?.createWritable && (await handle.requestPermission?.({ mode: 'readwrite' })) === 'granted') {
				const writable = await handle.createWritable();
				await writable.write(cleaned as BufferSource);
				await writable.close();
				toast.success('Metadata deleted');
				await display(shown.path, await handle.getFile(), handle);
				return;
			}
			downloadBlob(new Blob([cleaned as BlobPart], { type: 'image/png' }), shown.file.name);
			toast.success('Saved a copy without metadata');
		} catch {
			toast.error('Failed to delete metadata');
		}
	}

	onMount(() => {
		// The Players list marks friends and favorite friends, as upstream 0dfb3344 does.
		sidebarData.start();
		if (vrchatAuth.ownerUserId) {
			api.get<{ tags?: string[] }>(`/1/users/${encodeURIComponent(vrchatAuth.ownerUserId)}`).then(
				(me) => (supporter = me.tags?.includes('system_supporter') ?? false),
				() => {}
			);
		}
		// The original opens the last screenshot; here only when the folder may already be read.
		void lastScreenshot(false);
		return () => {
			if (shown) URL.revokeObjectURL(shown.url);
		};
	});

	const SECTION = 'mb-1.5 text-2xs font-medium tracking-[0.08em] text-muted-foreground uppercase';
	const TH = 'cursor-pointer border-b px-3 py-2 text-left text-2xs font-medium tracking-[0.08em] whitespace-nowrap text-muted-foreground uppercase select-none';
	const TD = 'overflow-hidden border-b px-3 py-2 text-sm text-ellipsis whitespace-nowrap';
	const columns = $derived<[keyof Row, string][]>([['dateTime', m.dialog_screenshot_metadata_col_date()], ['world', m.dialog_screenshot_metadata_col_world()], ...(hasMatchColumn ? ([['match', m.dialog_screenshot_metadata_col_match()]] as [keyof Row, string][]) : []), ['author', m.dialog_screenshot_metadata_col_author()], ['playerCount', m.dialog_screenshot_metadata_col_players()]]);
</script>

<svelte:head><title>Screenshot Metadata · VRCXD</title></svelte:head>
<svelte:window onkeydown={onKey} />

<input
	bind:this={fileInput}
	type="file"
	accept=".png,image/png"
	class="hidden"
	onchange={(e) => {
		const f = e.currentTarget.files?.[0];
		if (f) void display(f.name, f);
		e.currentTarget.value = '';
	}}
/>

<div class="flex h-full flex-col overflow-hidden p-4">
	<div class="ml-2 flex items-center gap-2">
		<Button variant="ghost" size="sm" class="mr-3" onclick={() => goto('/tools')}><ArrowLeft />{m.view_tools_header()}</Button>
		<span class="text-lg font-semibold">{m.dialog_screenshot_metadata_header()}</span>
	</div>
	<div class="my-2 flex flex-wrap items-center gap-2">
		<Button size="sm" variant="outline" onclick={browse}><FolderSearch />{m.dialog_screenshot_metadata_browse()}</Button>
		<Button size="sm" variant="outline" onclick={() => lastScreenshot(true)} disabled={listing || (!remote && !canPickFolder)}><ImageIcon />{m.dialog_screenshot_metadata_last_screenshot()}</Button>
		{#if agentCan('photo_library')}
			<Button size="sm" variant={remote ? 'secondary' : 'outline'} disabled={listing} onclick={useAgent}><FolderOpen />{m.dialog_screenshot_metadata_agent()}</Button>
		{/if}
		{#if canPickFolder}
			<Button size="sm" variant="outline" onclick={pickFolder} title={m.dialog_screenshot_metadata_photos_folder()}><FolderOpen />{folder ? folder.name : m.dialog_screenshot_metadata_photos_folder()}</Button>
		{/if}
		{#if canPickFolder || remote}
			<ToggleGroup.Root type="single" variant="outline" size="sm" value={currentKind} onValueChange={(v) => v && void openNewest(v as ImageKind)} title={m.dialog_screenshot_metadata_category_hint()}>
				{#each IMAGE_KINDS as kind (kind)}
					<ToggleGroup.Item value={kind} class="px-2.5">{KIND_LABELS[kind]()}</ToggleGroup.Item>
				{/each}
			</ToggleGroup.Root>
		{/if}
		<div class="flex-1"></div>
		<Input bind:value={search} placeholder={m.dialog_screenshot_metadata_search_placeholder()} class="h-8 w-[200px]" oninput={onSearchInput} disabled={listing || (!remote && !canPickFolder)} />
		<Select.Root
			type="single"
			value={searchType}
			onValueChange={(v) => {
				searchType = v as SearchType;
				onSearchInput();
			}}
		>
			<Select.Trigger size="sm" class="w-[150px]">{searchType}</Select.Trigger>
			<Select.Content>
				{#each SEARCH_TYPES as t (t)}<Select.Item value={t} label={t} />{/each}
			</Select.Content>
		</Select.Root>
		{#if searching}
			<span class="text-xs text-muted-foreground">Searching…</span>
		{:else if viewMode !== 'detail' && results.length}
			<span class="text-xs whitespace-pre-wrap">{m.dialog_screenshot_metadata_result_count({ count: results.length })}</span>
		{:else if resultIndex !== null}
			<span class="text-xs whitespace-pre-wrap">{resultIndex + 1}/{results.length}</span>
		{/if}
		<ToggleGroup.Root type="single" variant="outline" size="sm" value={viewMode} onValueChange={(v) => v && setViewMode(v)}>
			<ToggleGroup.Item value="detail" title={m.dialog_screenshot_metadata_view_detail()} aria-label={m.dialog_screenshot_metadata_view_detail()}><ImageIcon /></ToggleGroup.Item>
			<ToggleGroup.Item value="grid" title={m.dialog_screenshot_metadata_view_grid()} aria-label={m.dialog_screenshot_metadata_view_grid()}><LayoutGrid /></ToggleGroup.Item>
			{#if results.length}
				<ToggleGroup.Item value="table" title={m.dialog_screenshot_metadata_view_table()} aria-label={m.dialog_screenshot_metadata_view_table()}><List /></ToggleGroup.Item>
			{/if}
		</ToggleGroup.Root>
	</div>

	{#snippet folderButton(target: 'previousFolderFilePath' | 'nextFolderFilePath')}
		{@const previous = target === 'previousFolderFilePath'}
		<Button
			variant="outline"
			size="sm"
			class={previous ? 'rounded-r-none' : 'rounded-l-none border-l-0'}
			disabled={!neighbours[target]}
			title={previous ? m.dialog_screenshot_metadata_previous_folder() : m.dialog_screenshot_metadata_next_folder()}
			aria-label={previous ? m.dialog_screenshot_metadata_previous_folder() : m.dialog_screenshot_metadata_next_folder()}
			onclick={() => navigateCarousel(target, 'nextFilePath')}
		>
			{#if previous}<ChevronsLeft /><FolderOpen />{:else}<FolderOpen /><ChevronsRight />{/if}
		</Button>
	{/snippet}

	{#if viewMode === 'table'}
		<div class="min-h-0 flex-1 overflow-auto">
			<table class="w-full border-collapse text-compact">
				<thead class="sticky top-0 z-1 bg-background">
					<tr>
						{#each columns as [key, label] (key)}
							<th class={TH} onclick={() => toggleSort(key)}>{label}{#if sort.key === key}<span class="ml-1 text-3xs">{sort.asc ? '↑' : '↓'}</span>{/if}</th>
						{/each}
						<th class="{TH} w-24 cursor-default">{m.dialog_screenshot_metadata_col_resolution()}</th>
						<th class="w-8 border-b"></th>
					</tr>
				</thead>
				<tbody>
					{#each sortedResults as row, i (row.path)}
						<tr class={['group/row cursor-pointer transition-colors duration-100 hover:bg-accent', i === resultIndex && 'border-l-[3px] border-l-primary bg-accent']} onclick={() => selectResult(i)}>
							<td class={[TD, i === resultIndex && 'pl-[9px]']}>{row.dateFormatted}</td>
							<td class={TD}>{row.world || NONE}</td>
							{#if hasMatchColumn}<td class="{TD} text-primary">{row.match || NONE}</td>{/if}
							<td class="{TD} text-muted-foreground">{row.author || NONE}</td>
							<td class={TD}><span class="inline-flex items-center gap-1"><Users class="size-3 text-muted-foreground" />{row.playerCount}</span></td>
							<td class="{TD} text-xs text-muted-foreground">{row.resolution}</td>
							<td class="border-b py-2 pr-2"><ChevronRight class="size-4 text-muted-foreground opacity-0 transition-opacity duration-150 group-hover/row:opacity-100" /></td>
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	{:else if viewMode === 'grid'}
		<div class="flex min-h-0 flex-1 flex-col gap-2">
			{#if !isSearchGrid && currentFolderName}
				<div class="flex items-center gap-2">
					<div class="flex">
						{@render folderButton('previousFolderFilePath')}
						{@render folderButton('nextFolderFilePath')}
					</div>
					<span class="flex items-center gap-1 text-sm text-muted-foreground">
						<FolderOpen class="size-3.5" />{currentFolderName}
						<Badge variant="secondary" class="ml-1">{currentFolderFiles.length}</Badge>
					</span>
				</div>
			{/if}
			<ScreenshotGrid items={gridItems} current={shown?.path ?? ''} getFile={async (path) => (await folderIndex.get(path)?.handle.getFile()) ?? null} onselect={selectGridItem} />
		</div>
	{:else}
		<div class="grid min-h-0 flex-1 gap-4 overflow-hidden" style="grid-template-columns: 1fr 380px">
			<div class="flex min-h-0 flex-col items-center" role="region" aria-label="Screenshot" ondragover={(e) => e.preventDefault()} ondragenter={(e) => e.preventDefault()} ondrop={onDrop}>
				<div class="relative flex min-h-0 w-full flex-1 items-center justify-center">
					{#if shown}
						<button type="button" class="contents" aria-label={shown.name} onclick={() => imageViewer.show(shown?.url, shown?.file.name)}>
							<img class="max-h-full max-w-full cursor-pointer object-contain" src={shown.url} alt={shown.name} />
						</button>
						<Button variant="ghost" size="icon" aria-label={m.view_player_list_photon_previous()} class="absolute top-1/2 left-2 -translate-y-1/2 rounded-full bg-background/50 opacity-0 transition-opacity hover:opacity-100" onclick={() => step(-1)}><ChevronLeft /></Button>
						<Button variant="ghost" size="icon" aria-label={m.table_pagination_next()} class="absolute top-1/2 right-2 -translate-y-1/2 rounded-full bg-background/50 opacity-0 transition-opacity hover:opacity-100" onclick={() => step(1)}><ChevronRight /></Button>
					{:else}
						<span class="text-sm text-muted-foreground">{m.dialog_screenshot_metadata_drag()}</span>
					{/if}
				</div>
				<div class="flex shrink-0 flex-col items-center justify-center gap-1 py-2">
					{#if currentFolderName}
						<span class="flex items-center gap-1 text-xs text-muted-foreground"><FolderOpen class="size-3.5" />{currentFolderName}</span>
					{/if}
					<div class="flex rounded-lg shadow-lg">
						{#if resultIndex === null}{@render folderButton('previousFolderFilePath')}{/if}
						<Button variant="outline" size="sm" class={['rounded-none', resultIndex === null ? 'border-l-0' : 'rounded-l-md']} onclick={() => step(-1)}><ArrowLeft /><kbd class="ml-1 rounded border px-1 text-3xs">{isMac ? '⌥' : 'Alt'}</kbd><kbd class="rounded border px-1 text-3xs">←</kbd></Button>
						<Button variant="outline" size="sm" class={['rounded-none border-l-0', resultIndex !== null && 'rounded-r-md']} onclick={() => step(1)}><kbd class="ml-1 rounded border px-1 text-3xs">{isMac ? '⌥' : 'Alt'}</kbd><kbd class="rounded border px-1 text-3xs">→</kbd><ArrowRight /></Button>
						{#if resultIndex === null}{@render folderButton('nextFolderFilePath')}{/if}
					</div>
				</div>
			</div>
			<div class="overflow-y-auto pr-1">
				{#if results.length}
					<Button variant="ghost" size="sm" class="mb-2" onclick={() => (viewMode = listViewMode)}><ArrowLeft class="size-3.5" />{m.dialog_screenshot_metadata_back_to_results({ count: results.length })}</Button>
				{/if}
				{#if error}
					<pre class="text-xs whitespace-pre-wrap">{error}</pre>
				{/if}
				{#if shown}
					{@const meta = shown.metadata}
					{#if !error && (meta.world.instanceId || meta.world.name || meta.author.id || meta.author.displayName)}
						<div class="pb-4">
							<h4 class={SECTION}>{m.dialog_launch_location()}</h4>
							{#if meta.world.instanceId || meta.world.name}<Location location={meta.world.instanceId || meta.world.id} hint={meta.world.name ?? ''} />{/if}
							{#if meta.author.id || meta.author.displayName}
								<div class="flex items-center gap-1 text-muted-foreground">
									<Camera class="size-3.5 shrink-0" />
									<button type="button" class="truncate hover:underline" onclick={() => lookupUser({ userId: meta.author.id || null, displayName: meta.author.displayName })}>{meta.author.displayName || meta.author.id}</button>
								</div>
							{/if}
						</div>
					{/if}
					<div class="border-t pt-4 pb-4">
						<h4 class={SECTION}>{m.dialog_screenshot_metadata_section_file_info()}</h4>
						{#if shown.dateTime}<span class="text-sm">{formatDateFilter(new Date(shown.dateTime).toISOString(), 'long')}</span><br />{/if}
						<span class="text-xs text-muted-foreground">{shown.resolution} · {(shown.file.size / 1024 / 1024).toFixed(2)} MB</span>
						<br />
						<span class="text-xs text-muted-foreground/60">{shown.name}</span>
						{#if shown.path !== shown.file.name}<br /><span class="text-xs text-muted-foreground/60">{shown.path}</span>{/if}
					</div>
					{#if !error && meta.note}
						<div class="border-t pt-4 pb-4">
							<h4 class={SECTION}>{m.dialog_user_info_note()}</h4>
							<span class="text-sm text-muted-foreground">{meta.note}</span>
						</div>
					{/if}
					<div class="border-t pt-4 pb-4">
						<h4 class={SECTION}>{m.dialog_group_member_moderation_actions()}</h4>
						<div class="flex flex-wrap gap-2">
							<Button size="sm" variant="outline" onclick={copyImage}><Copy />{m.dialog_screenshot_metadata_copy_image()}</Button>
							{#if supporter}<Button size="sm" variant="outline" disabled={uploading} onclick={upload}><Upload />{m.dialog_gallery_icons_upload()}</Button>{/if}
							{#if !error}<Button size="sm" variant="destructive" onclick={deleteMetadata}><Trash2 />{m.dialog_screenshot_metadata_delete_metadata()}</Button>{/if}
						</div>
					</div>
					{#if meta.players.length}
						<div class="border-t pt-4 pb-4">
							<h4 class={SECTION}>{m.dialog_screenshot_metadata_section_players()} ({meta.players.length})</h4>
							<div class="flex flex-wrap gap-1">
								{#each meta.players as user, i (`${user.id}:${i}`)}
									<Badge variant="secondary" class="cursor-pointer transition-colors hover:bg-accent" onclick={() => lookupUser({ userId: user.id || null, displayName: user.displayName })}>{user.displayName}{#if friendBadge(user.id, (id) => sidebarData.isFriend(id), favorites)}<span>{friendBadge(user.id, (id) => sidebarData.isFriend(id), favorites)}</span>{/if}</Badge>
								{/each}
							</div>
						</div>
					{/if}
				{/if}
			</div>
		</div>
	{/if}
</div>
