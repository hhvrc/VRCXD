<script lang="ts">
	import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
	import { m } from '#lib/paraglide/messages.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { onMount, tick, untrack } from 'svelte';
	import type Graph from 'graphology';
	import type Sigma from 'sigma';
	import Check from '@lucide/svelte/icons/check';
	import ChevronsUpDown from '@lucide/svelte/icons/chevrons-up-down';
	import EyeOff from '@lucide/svelte/icons/eye-off';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Settings from '@lucide/svelte/icons/settings';
	import UserIcon from '@lucide/svelte/icons/user';
	import { Button } from '#lib/components/ui/button/index.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as Empty from '#lib/components/ui/empty/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Label } from '#lib/components/ui/label/index.js';
	import * as Popover from '#lib/components/ui/popover/index.js';
	import { Progress } from '#lib/components/ui/progress/index.js';
	import * as Sheet from '#lib/components/ui/sheet/index.js';
	import { Slider } from '#lib/components/ui/slider/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { accountPath, api, ApiError } from '#lib/api/client.js';
	import type { MutualGraphFetchStatus, MutualGraphSnapshot, MutualRefreshResult } from '#lib/api/types.js';
	import { isDarkMode } from '#lib/activity/charts.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import {
		applyCommunitySeparation,
		applyEdgeCurvature,
		assignCommunitiesAndColors,
		buildMutualGraph,
		clamp,
		COMMUNITY_SEPARATION_MAX,
		COMMUNITY_SEPARATION_MIN,
		EDGE_CURVATURE_MAX,
		EDGE_CURVATURE_MIN,
		ensureMutualSharing,
		LAYOUT_DEFAULTS,
		LAYOUT_ITERATIONS_MAX,
		LAYOUT_ITERATIONS_MIN,
		LAYOUT_SPACING_MAX,
		LAYOUT_SPACING_MIN,
		pickerItems as mutualPickerItems,
		serializeGraph,
		toMutualMap,
		type MutualMap
	} from '#lib/activity/mutual-graph.js';

	// The original's Mutual Friend Network: every friend and the friends they share with the
	// account as a force-directed graph (Sigma + graphology, layout in a worker, Louvain
	// communities for colour). The data is fetched by the server on request
	// (POST /1/accounts/{id}/mutuals/fetch) and read back from GET .../mutuals; while a fetch
	// runs the page polls its progress. The graph itself is activity/mutual-graph.ts.

	const KEYS = {
		iterations: 'VRCX_MutualGraphLayoutIterations',
		spacing: 'VRCX_MutualGraphLayoutSpacing',
		curvature: 'VRCX_MutualGraphEdgeCurvature',
		separation: 'VRCX_MutualGraphCommunitySeparation',
		excluded: 'VRCX_MutualGraphExcludedFriends'
	};

	let snapshot = $state<MutualGraphSnapshot | null>(null);
	let fetchStatus = $state<MutualGraphFetchStatus | null>(null);
	let isLoadingSnapshot = $state(false);
	let loadError = $state('');
	let statusMessage = $state('');
	let graphNodeCount = $state(0);
	let hasFetched = $state(false);
	let promptOpen = $state(false);
	let sharingPrompt = $state<((ok: boolean) => void) | null>(null);
	let confirmNonFriendId = $state<string | null>(null);
	let isRefreshingNode = $state(false);
	let contextMenuNodeId = $state<string | null>(null);

	let layoutIterations = $state(clamp(readSetting(KEYS.iterations, LAYOUT_DEFAULTS.layoutIterations), LAYOUT_ITERATIONS_MIN, LAYOUT_ITERATIONS_MAX));
	let layoutSpacing = $state(clamp(readSetting(KEYS.spacing, LAYOUT_DEFAULTS.layoutSpacing), LAYOUT_SPACING_MIN, LAYOUT_SPACING_MAX));
	let edgeCurvature = $state(clamp(readSetting(KEYS.curvature, LAYOUT_DEFAULTS.edgeCurvature), EDGE_CURVATURE_MIN, EDGE_CURVATURE_MAX));
	let communitySeparation = $state(clamp(readSetting(KEYS.separation, LAYOUT_DEFAULTS.communitySeparation), COMMUNITY_SEPARATION_MIN, COMMUNITY_SEPARATION_MAX));
	let excludedFriendIds = $state<string[]>(readSetting<string[]>(KEYS.excluded, []));
	let lastLayoutSpacing = untrack(() => layoutSpacing);

	let selectedFriendId = $state<string | null>(null);
	let goToOpen = $state(false);
	let goToSearch = $state('');
	let excludeOpen = $state(false);
	let excludeSearch = $state('');

	let graphContainer = $state<HTMLDivElement | null>(null);
	let sigmaInstance: Sigma | null = null;
	let currentGraph: Graph | null = null;
	let hoveredNode: string | null = null;
	let hoveredNeighbors = new Set<string>();
	let lastMutualMap: MutualMap | null = null;
	let layoutWorker: Worker | null = null;
	let layoutRequestId = 0;
	const layoutResolvers = new Map<number, { resolve: (p: Record<string, { x: number; y: number }>) => void; reject: (e: Error) => void }>();
	let layoutQueue: Promise<unknown> = Promise.resolve();
	let pendingLayoutUpdate: ReturnType<typeof setTimeout> | null = null;
	let pollTimer: ReturnType<typeof setTimeout> | null = null;

	const isFetching = $derived(fetchStatus?.running ?? false);
	const totalFriends = $derived(snapshot ? Object.keys(snapshot.friends).length : 0);
	const isOptOut = $derived(snapshot?.optedOut ?? false);
	const graphReady = $derived(graphNodeCount > 0);
	const fetchButtonDisabled = $derived(isFetching || totalFriends === 0 || isLoadingSnapshot);
	const fetchButtonLabel = $derived(hasFetched ? 'Fetch Again' : 'Start Fetch');

	const progressPercent = $derived(fetchStatus && fetchStatus.total
		? Math.min(100, Math.round(fetchStatus.processed / fetchStatus.total * 100))
		: 0);

	const pickerItems = $derived(mutualPickerItems(lastMutualMap, snapshot?.names, vrchatAuth.ownerUserId));
	const goToItems = $derived(pickerItems.filter((i) => i.label.toLowerCase().includes(goToSearch.toLowerCase())).slice(0, 200));
	const excludeItems = $derived(pickerItems.filter((i) => i.label.toLowerCase().includes(excludeSearch.toLowerCase())).slice(0, 200));

	function nameOf(id: string): string {
		return snapshot?.names[id] || id;
	}

	// ---- layout worker ---------------------------------------------------------------------
	function getLayoutWorker(): Worker {
		if (!layoutWorker) {
			layoutWorker = new Worker(new URL('../../lib/activity/graph-layout.worker.ts', import.meta.url), { type: 'module' });
			layoutWorker.addEventListener('message', (event: MessageEvent) => {
				const { requestId, positions, error } = event.data;
				const resolver = layoutResolvers.get(requestId);
				if (!resolver) return;
				layoutResolvers.delete(requestId);
				if (error) resolver.reject(new Error(error));
				else resolver.resolve(positions);
			});
			layoutWorker.addEventListener('error', (err) => {
				for (const [id, resolver] of layoutResolvers) {
					resolver.reject(new Error(err.message));
					layoutResolvers.delete(id);
				}
			});
		}
		return layoutWorker;
	}

	async function runLayout(graph: Graph, { reinitialize = false } = {}) {
		const spacing = clamp(layoutSpacing, LAYOUT_SPACING_MIN, LAYOUT_SPACING_MAX);
		const deltaSpacing = spacing - lastLayoutSpacing;
		lastLayoutSpacing = spacing;
		const { nodes, edges } = serializeGraph(graph);
		const worker = getLayoutWorker();
		const id = ++layoutRequestId;
		const task = layoutQueue.then(async () => {
			const positions = await new Promise<Record<string, { x: number; y: number }>>((resolve, reject) => {
				layoutResolvers.set(id, { resolve, reject });
				worker.postMessage({ requestId: id, nodes, edges, settings: { layoutIterations, layoutSpacing: spacing, deltaSpacing, reinitialize } });
			});
			for (const [nodeId, pos] of Object.entries(positions)) {
				if (graph.hasNode(nodeId)) graph.mergeNodeAttributes(nodeId, { x: pos.x, y: pos.y });
			}
		});
		layoutQueue = task.catch(() => {});
		return task;
	}

	function scheduleLayoutUpdate(shouldRunLayout: boolean) {
		if (!currentGraph) return;
		if (pendingLayoutUpdate) clearTimeout(pendingLayoutUpdate);
		pendingLayoutUpdate = setTimeout(async () => {
				pendingLayoutUpdate = null;
				if (!currentGraph) return;
				try {
					applyEdgeCurvature(currentGraph, edgeCurvature);
					if (shouldRunLayout) {
						await runLayout(currentGraph, { reinitialize: false });
						applyCommunitySeparation(currentGraph, communitySeparation);
					}
					renderGraph(currentGraph);
			} catch (err) {
					console.error('[MutualNetworkGraph] Layout update failed', err);
				}
		}, 100);
	}

	// ---- graph build and render ------------------------------------------------------------
	async function buildGraph(mutualMap: MutualMap): Promise<Graph> {
		const graph = buildMutualGraph(mutualMap, excludedFriendIds, snapshot?.names, snapshot?.meta);
		if (graph.order > 1) {
			await runLayout(graph, { reinitialize: true });
			assignCommunitiesAndColors(graph);
			applyCommunitySeparation(graph, communitySeparation);
			applyEdgeCurvature(graph, edgeCurvature);
		}
		graphNodeCount = graph.order;
		return graph;
	}

	function renderLastFetchedAttachment({ attributes, pixelRatio }: { attributes: Record<string, unknown>; pixelRatio: number }) {
		if (!attributes.lastFetchedAt) return null;
		const text = `Last fetched: ${formatDateFilter(String(attributes.lastFetchedAt), 'long')}`;
		const fontSize = 10;
		const font = `${fontSize}px sans-serif`;
		const paddingX = 6;
		const paddingY = 3;
		const canvas = document.createElement('canvas');
		const ctx = canvas.getContext('2d')!;
		ctx.font = font;
		const width = Math.ceil(ctx.measureText(text).width) + paddingX * 2;
		const height = fontSize + paddingY * 2;
		canvas.width = width * pixelRatio;
		canvas.height = height * pixelRatio;
		ctx.scale(pixelRatio, pixelRatio);
		ctx.fillStyle = '#ffffff';
		ctx.fillRect(0, 0, width, height);
		ctx.font = font;
		ctx.textBaseline = 'middle';
		ctx.fillStyle = attributes.optedOut ? '#dc2626' : '#6b7280';
		ctx.fillText(text, paddingX, height / 2);
		return { type: 'canvas', canvas } as const;
	}

	// Sigma touches WebGL at import time, so it is loaded in the browser only (the routes are prerendered).
	async function renderGraph(graph: Graph, forceRecreate = false) {
		if (!graphContainer) return;
		const container = graphContainer;
		const { width, height } = container.getBoundingClientRect();
		if (!width || !height) {
			requestAnimationFrame(() => renderGraph(graph, forceRecreate));
			return;
		}
		const [{ default: SigmaClass }, { pathCurved }, { layerBorder }] = await Promise.all([import('sigma'), import('sigma/rendering'), import('@sigma/node-border')]);
		if (!graphContainer) return;
		const dark = isDarkMode();
		const labelColor = dark ? '#ffffff' : '#000000';
		const EDGE_BASE = dark ? '#334155' : '#cbd5e1';
		const EDGE_ACTIVE = dark ? '#bac1c9' : '#475569';
		const NODE_FADED = dark ? 'rgba(148,163,184,0.04)' : 'rgba(100,116,139,0.06)';
		const LABEL_BACKGROUND = dark ? 'rgba(10,10,10,0.65)' : 'rgba(255,255,255,0.7)';

		let cameraState: unknown = null;
		if (sigmaInstance && forceRecreate) {
			try {
				cameraState = sigmaInstance.getCamera().getState();
			} catch {
				// keep default
			}
			sigmaInstance.kill();
			sigmaInstance = null;
		}
		hoveredNode = null;
		hoveredNeighbors = new Set();
		if (sigmaInstance) {
			sigmaInstance.setGraph(graph);
			sigmaInstance.refresh();
			return;
		}

		// eslint-disable-next-line @typescript-eslint/no-explicit-any
		const SigmaCtor = SigmaClass as any;
		const instance = new SigmaCtor(graph, container, {
			primitives: {
				nodes: {
					layers: [layerBorder({ borders: [{ size: 0.1, color: '#f2f2f2', mode: 'relative' }, { size: 0, color: { attribute: 'color' }, fill: true }] })],
					label: {},
					backdrop: {},
					labelAttachments: { lastFetched: renderLastFetchedAttachment }
				},
				edges: { paths: [pathCurved()] }
			},
			settings: { allowInvalidContainer: true, renderLabels: true, itemSizesReference: 'screen', labelRenderedSizeThreshold: 10 },
			// eslint-disable-next-line @typescript-eslint/no-explicit-any
			nodeReducer: (node: string, data: any, attrs: any) => {
				// eslint-disable-next-line @typescript-eslint/no-explicit-any
				const res: any = { labelColor, labelBackgroundColor: LABEL_BACKGROUND, labelBackgroundPadding: 2 };
				if (attrs.optedOut) res.borderColor = '#9ca3af';
				if (!hoveredNode) {
					res.color = attrs.optedOut ? '#d1d5db' : data.color;
					res.zIndex = 1;
					return res;
				}
				if (node === hoveredNode) {
					res.color = '#facc15';
					res.size = (attrs.size || 4) * 1.2;
					res.label = `${data.label} (${hoveredNeighbors.size})`;
					res.labelColor = '#111827';
					res.labelBackgroundColor = null;
					res.labelVisibility = 'visible';
					res.labelAttachment = attrs.lastFetchedAt ? 'lastFetched' : null;
					res.zIndex = 3;
					return res;
				}
				if (hoveredNeighbors.has(node)) {
					res.labelVisibility = 'visible';
					res.zIndex = 2;
					return res;
				}
				res.color = NODE_FADED;
				res.size = 0.7;
				res.labelVisibility = 'hidden';
				res.zIndex = 0;
				return res;
			},
			// eslint-disable-next-line @typescript-eslint/no-explicit-any
			edgeReducer: (edge: string, _data: any, _attrs: any, _state: any, _graphState: any, g: Graph) => {
				if (!hoveredNode) return { color: EDGE_BASE };
				const [s, t] = g.extremities(edge);
				if (s === hoveredNode || t === hoveredNode) return { color: EDGE_ACTIVE };
				return { visibility: 'hidden' };
			}
		});
		sigmaInstance = instance as Sigma;
		if (cameraState) {
			try {
				// eslint-disable-next-line @typescript-eslint/no-explicit-any
				sigmaInstance.getCamera().setState(cameraState as any);
			} catch {
				// keep default
			}
		}
		instance.on('beforeRender', () => {
			if (hoveredNode && instance.labelRenderer) instance.labelRenderer.labelsDirty = true;
		});
		instance.on('enterNode', ({ node }: { node: string }) => {
			hoveredNode = node;
			hoveredNeighbors = new Set(instance.getGraph().neighbors(node));
			instance.refresh();
		});
		instance.on('leaveNode', () => {
			hoveredNode = null;
			hoveredNeighbors = new Set();
			instance.refresh();
		});
		instance.on('clickNode', ({ node }: { node: string }) => {
			if (node) userDialog.open(node);
		});
		instance.on('rightClickNode', ({ node }: { node: string }) => {
			contextMenuNodeId = node || null;
		});
		instance.on('rightClickStage', () => {
			contextMenuNodeId = null;
		});
	}

	async function applyGraph(mutualMap: MutualMap) {
		lastMutualMap = mutualMap;
		const graph = await buildGraph(mutualMap);
		currentGraph = graph;
		await renderGraph(graph);
	}

	function navigateToFriend(friendId: string | null) {
		selectedFriendId = friendId;
		goToOpen = false;
		if (!friendId || !currentGraph || !sigmaInstance || !currentGraph.hasNode(friendId)) return;
		const display = sigmaInstance.getNodeDisplayData(friendId);
		if (!display) return;
		sigmaInstance.getCamera().animate({ x: display.x, y: display.y, ratio: 0.15 }, { duration: 300 });
	}

	// ---- data ------------------------------------------------------------------------------
	async function loadSnapshot({ prompt = true } = {}) {
		const accountId = vrchatAuth.ownerUserId;
		if (!accountId || isLoadingSnapshot) return;
		isLoadingSnapshot = true;
		loadError = '';
		let askSharing = false;
		try {
			snapshot = await api.get<MutualGraphSnapshot>(accountPath(accountId, '/mutuals'));
			fetchStatus = snapshot.fetch;
			hasFetched = !!snapshot.fetch.lastCompletedAt || Object.keys(snapshot.meta).length > 0;
			const hasLinks = Object.values(snapshot.friends).some((m) => m.length > 0);
			if (!hasLinks) {
				graphNodeCount = 0;
				if (totalFriends === 0) statusMessage = 'You have no friends to process';
				else if (isOptOut && prompt && !isFetching) askSharing = true;
				else if (isOptOut) statusMessage = 'Mutual friends sharing is currently disabled for this account; enable it in VRChat to fetch the graph.';
				else if (prompt && !isFetching && !hasFetched) promptOpen = true;
			} else {
				await applyGraph(toMutualMap(snapshot));
			}
			if (snapshot.fetch.running) startPolling();
		} catch (err) {
			loadError = ApiError.from(err).message;
		} finally {
			isLoadingSnapshot = false;
		}
		// As the original's loadGraphFromDatabase: with nothing fetched and sharing off, ask to turn
		// it on, and once it is on, offer the first fetch.
		if (askSharing && (await enableSharing())) {
			await loadSnapshot({ prompt: false });
			if (!isFetching && !hasFetched && totalFriends > 0) promptOpen = true;
		}
	}

	/** Asks to turn mutual friends sharing on when it is off; whether a fetch may go ahead. */
	async function enableSharing(): Promise<boolean> {
		try {
			const ok = await ensureMutualSharing(
				isOptOut,
				() => new Promise<boolean>((resolve) => (sharingPrompt = resolve)),
				() => sidebarData.saveOptions({ hasSharedConnectionsOptOut: false })
			);
			if (ok && snapshot) snapshot = { ...snapshot, optedOut: false };
			return ok;
		} catch (err) {
			statusMessage = ApiError.from(err).message;
			return false;
		}
	}

	function answerSharing(ok: boolean) {
		const resolve = sharingPrompt;
		sharingPrompt = null;
		resolve?.(ok);
	}

	function startPolling() {
		if (pollTimer) return;
		const poll = async () => {
			const accountId = vrchatAuth.ownerUserId;
			if (!accountId) return;
			try {
				fetchStatus = await api.get<MutualGraphFetchStatus>(accountPath(accountId, '/mutuals/fetch'));
			} catch {
				// try again next tick
			}
			if (fetchStatus?.running) {
				pollTimer = setTimeout(poll, 1500);
			} else {
				pollTimer = null;
				statusMessage = fetchStatus?.cancelRequested ? 'Fetch cancelled' : 'Mutual friend network graph is ready';
				await loadSnapshot({ prompt: false });
			}
		};
		pollTimer = setTimeout(poll, 1500);
	}

	async function startFetch() {
		const accountId = vrchatAuth.ownerUserId;
		if (!accountId || isFetching) return;
		promptOpen = false;
		if (!(await enableSharing())) return;
		try {
			await api.post(accountPath(accountId, '/mutuals/fetch'));
			statusMessage = 'Started fetching';
			fetchStatus = { running: true, cancelRequested: false, processed: 0, total: totalFriends, lastCompletedAt: fetchStatus?.lastCompletedAt ?? null };
			startPolling();
		} catch (err) {
			statusMessage = ApiError.from(err).message;
		}
	}

	async function cancelFetch() {
		const accountId = vrchatAuth.ownerUserId;
		if (!accountId) return;
		try {
			await api.delete(accountPath(accountId, '/mutuals/fetch'));
			if (fetchStatus) fetchStatus = { ...fetchStatus, cancelRequested: true };
		} catch (err) {
			statusMessage = ApiError.from(err).message;
		}
	}

	async function refreshNode(nodeId: string) {
		const accountId = vrchatAuth.ownerUserId;
		if (!accountId || isRefreshingNode) return;
		isRefreshingNode = true;
		try {
			const result = await api.post<MutualRefreshResult>(accountPath(accountId, `/mutuals/${encodeURIComponent(nodeId)}/refresh`));
			if (result.optedOut) statusMessage = 'This user has disabled mutual friends sharing. Existing data has been preserved.';
			else if (result.success) statusMessage = `Mutual friends data updated for ${nameOf(nodeId)}`;
			else statusMessage = 'Failed to refresh mutual friends data';
			await loadSnapshot({ prompt: false });
		} catch (err) {
			statusMessage = `Failed to refresh mutual friends data: ${ApiError.from(err).message}`;
		} finally {
			isRefreshingNode = false;
		}
	}

	function handleNodeMenuRefresh() {
		const nodeId = contextMenuNodeId;
		contextMenuNodeId = null;
		if (!nodeId) return;
		if (snapshot && !(nodeId in snapshot.friends)) {
			confirmNonFriendId = nodeId;
			return;
		}
		refreshNode(nodeId);
	}

	function handleNodeMenuHide() {
		if (contextMenuNodeId && !excludedFriendIds.includes(contextMenuNodeId)) excludedFriendIds = [...excludedFriendIds, contextMenuNodeId];
		contextMenuNodeId = null;
	}

	function toggleExcluded(id: string) {
		excludedFriendIds = excludedFriendIds.includes(id) ? excludedFriendIds.filter((x) => x !== id) : [...excludedFriendIds, id];
	}

	function resetLayoutSettings() {
		layoutIterations = LAYOUT_DEFAULTS.layoutIterations;
		layoutSpacing = LAYOUT_DEFAULTS.layoutSpacing;
		edgeCurvature = LAYOUT_DEFAULTS.edgeCurvature;
		communitySeparation = LAYOUT_DEFAULTS.communitySeparation;
		excludedFriendIds = [];
	}

	// Persist and re-layout on setting changes (the original's watchers).
	let settingsReady = false;
	$effect(() => {
		void layoutIterations;
		void layoutSpacing;
		if (!settingsReady) return;
		storeSetting(KEYS.iterations, layoutIterations);
		storeSetting(KEYS.spacing, layoutSpacing);
		untrack(() => scheduleLayoutUpdate(true));
	});
	$effect(() => {
		void edgeCurvature;
		if (!settingsReady) return;
		storeSetting(KEYS.curvature, edgeCurvature);
		untrack(() => scheduleLayoutUpdate(false));
	});
	$effect(() => {
		void communitySeparation;
		if (!settingsReady) return;
		storeSetting(KEYS.separation, communitySeparation);
		untrack(() => scheduleLayoutUpdate(true));
	});
	$effect(() => {
		void excludedFriendIds;
		if (!settingsReady) return;
		storeSetting(KEYS.excluded, excludedFriendIds);
		untrack(() => {
			if (lastMutualMap) applyGraph(lastMutualMap).catch((err) => console.error('[MutualNetworkGraph] Failed to apply graph after exclude change', err));
		});
	});

	onMount(() => {
		tick().then(() => settingsReady = true);
		const observer = new ResizeObserver(() => sigmaInstance?.refresh());
		if (graphContainer) observer.observe(graphContainer);
		return () => {
			observer.disconnect();
			if (pollTimer) clearTimeout(pollTimer);
			if (pendingLayoutUpdate) clearTimeout(pendingLayoutUpdate);
			sigmaInstance?.kill();
			sigmaInstance = null;
			currentGraph = null;
			if (layoutWorker) {
				for (const [id, resolver] of layoutResolvers) {
					resolver.reject(new Error('Component unmounted'));
					layoutResolvers.delete(id);
				}
				layoutWorker.terminate();
				layoutWorker = null;
			}
		};
	});

	$effect(() => {
		if (!vrchatAuth.ownerUserId) return;
		untrack(() => loadSnapshot());
	});
</script>

<svelte:head>
	<title>Mutual Friend Network · VRCXD</title>
</svelte:head>

<Tooltip.Provider>
	{#if !vrchatAuth.ownerUserId}
		<LoginRequired>{m.view_charts_mutual_friend_login()}</LoginRequired>
	{:else}
		<div class="mt-0 flex min-h-[calc(100vh-140px)] flex-col items-center">
			<div class="flex w-full items-center">
				<div class="flex items-center gap-3 pb-3">
					<div>
						{#if isFetching}
							<Button variant="destructive" disabled={fetchStatus?.cancelRequested} title={m.view_charts_mutual_friend_actions_stop_fetching()} onclick={cancelFetch}>
								<Spinner />
								{m.view_charts_mutual_friend_actions_stop()}
							</Button>
						{:else}
							<Button disabled={fetchButtonDisabled} title={fetchButtonLabel} onclick={startFetch}>{fetchButtonLabel}</Button>
						{/if}
					</div>
					{#if graphReady}
						<Popover.Root bind:open={goToOpen}>
							<Popover.Trigger>
								{#snippet child({ props })}
									<Button {...props} variant="outline" class="min-w-60 justify-between font-normal" role="combobox">
										<span class="truncate">{selectedFriendId ? nameOf(selectedFriendId) : 'Go to friend'}</span>
										<ChevronsUpDown class="ml-2 size-4 shrink-0 opacity-50" />
									</Button>
								{/snippet}
							</Popover.Trigger>
							<Popover.Content class="w-72 p-2" align="start">
								<Input placeholder={m.view_charts_mutual_friend_actions_go_to_friend()} bind:value={goToSearch} class="mb-2 h-8" />
								<div class="max-h-72 overflow-y-auto">
									{#each goToItems as item (item.value)}
										<button type="button" class="flex w-full items-center rounded-md p-1.5 text-left text-compact hover:bg-accent" onclick={() => navigateToFriend(item.value === selectedFriendId ? null : item.value)}>
											<span class="block flex-1 truncate font-medium leading-4.5">{item.label}</span>
											<Check class="ml-auto size-4 {item.value === selectedFriendId ? 'opacity-100' : 'opacity-0'}" />
										</button>
									{/each}
								</div>
							</Popover.Content>
						</Popover.Root>
					{/if}
				</div>
				<div class="ml-auto flex items-center gap-2">
					<Sheet.Root>
						<Sheet.Trigger>
							{#snippet child({ props })}
								<Button {...props} class="rounded-full" size="icon" variant="ghost" title={m.view_charts_mutual_friend_settings_title()} aria-label={m.view_charts_mutual_friend_settings_title()}>
									<Settings />
								</Button>
							{/snippet}
						</Sheet.Trigger>
						<Sheet.Content side="right" class="w-90 overflow-y-auto">
							<Sheet.Header>
								<Sheet.Title>{m.view_charts_mutual_friend_settings_title()}</Sheet.Title>
							</Sheet.Header>
							<div class="mt-4 flex flex-col gap-4 p-4">
								<div>
									<Label>{m.view_charts_mutual_friend_settings_layout_iterations()}</Label>
									<div class="mt-2 flex items-center gap-3">
										<Slider type="single" bind:value={layoutIterations} min={LAYOUT_ITERATIONS_MIN} max={LAYOUT_ITERATIONS_MAX} step={100} />
										<span class="min-w-12 text-right text-sm text-muted-foreground tabular-nums">{layoutIterations}</span>
									</div>
									<p class="mt-1 text-xs text-muted-foreground">{m.view_charts_mutual_friend_settings_layout_iterations_help()}</p>
								</div>
								<div>
									<Label>{m.view_charts_mutual_friend_settings_layout_spacing()}</Label>
									<div class="mt-2 flex items-center gap-3">
										<Slider type="single" bind:value={layoutSpacing} min={LAYOUT_SPACING_MIN} max={LAYOUT_SPACING_MAX} step={1} />
										<span class="min-w-12 text-right text-sm text-muted-foreground tabular-nums">{layoutSpacing}</span>
									</div>
									<p class="mt-1 text-xs text-muted-foreground">{m.view_charts_mutual_friend_settings_layout_spacing_help()}</p>
								</div>
								<div>
									<Label>{m.view_charts_mutual_friend_settings_edge_curvature()}</Label>
									<div class="mt-2 flex items-center gap-3">
										<Slider type="single" bind:value={edgeCurvature} min={EDGE_CURVATURE_MIN} max={EDGE_CURVATURE_MAX} step={0.01} />
										<span class="min-w-12 text-right text-sm text-muted-foreground tabular-nums">{edgeCurvature.toFixed(2)}</span>
									</div>
									<p class="mt-1 text-xs text-muted-foreground">{m.view_charts_mutual_friend_settings_edge_curvature_help()}</p>
								</div>
								<div>
									<Label>{m.view_charts_mutual_friend_settings_community_separation()}</Label>
									<div class="mt-2 flex items-center gap-3">
										<Slider type="single" bind:value={communitySeparation} min={COMMUNITY_SEPARATION_MIN} max={COMMUNITY_SEPARATION_MAX} step={0.1} />
										<span class="min-w-12 text-right text-sm text-muted-foreground tabular-nums">{communitySeparation.toFixed(1)}</span>
									</div>
									<p class="mt-1 text-xs text-muted-foreground">{m.view_charts_mutual_friend_settings_community_separation_help()}</p>
								</div>
							</div>
							<div class="flex flex-col gap-4 p-4">
								<div>
									<Label>{m.view_charts_mutual_friend_settings_exclude_friends()}</Label>
									<Popover.Root bind:open={excludeOpen}>
										<Popover.Trigger>
											{#snippet child({ props })}
												<Button {...props} variant="outline" class="mt-2 w-full justify-between font-normal" role="combobox">
													<span class="truncate">{excludedFriendIds.length ? excludedFriendIds.map(nameOf).join(', ') : 'Select friends to exclude'}</span>
													<ChevronsUpDown class="ml-2 size-4 shrink-0 opacity-50" />
												</Button>
											{/snippet}
										</Popover.Trigger>
										<Popover.Content class="w-72 p-2" align="start">
											<Input placeholder={m.view_charts_mutual_friend_actions_go_to_friend()} bind:value={excludeSearch} class="mb-2 h-8" />
											<div class="max-h-72 overflow-y-auto">
												{#each excludeItems as item (item.value)}
													<button type="button" class="flex w-full items-center rounded-md p-1.5 text-left text-compact hover:bg-accent" onclick={() => toggleExcluded(item.value)}>
														<span class="block flex-1 truncate font-medium leading-4.5">{item.label}</span>
														<Check class="ml-auto size-4 {excludedFriendIds.includes(item.value) ? 'opacity-100' : 'opacity-0'}" />
													</button>
												{/each}
											</div>
										</Popover.Content>
									</Popover.Root>
									<p class="mt-1 text-xs text-muted-foreground">{m.view_charts_mutual_friend_settings_exclude_friends_help()}</p>
								</div>
							</div>
							<div class="p-4 pt-0">
								<Button variant="outline" size="sm" class="w-full" onclick={resetLayoutSettings}>{m.view_charts_mutual_friend_settings_reset_defaults()}</Button>
							</div>
						</Sheet.Content>
					</Sheet.Root>

					{#if isFetching && fetchStatus}
						<div class="grid w-70 grid-cols-[repeat(auto-fit,minmax(150px,1fr))] items-center rounded-md bg-transparent p-3">
							<div class="mb-1 flex justify-between text-sm">
								<span class="mr-1">{m.view_charts_mutual_friend_progress_friends_processed()}</span>
								<strong>{fetchStatus.processed} / {fetchStatus.total}</strong>
							</div>
							<Progress value={progressPercent} class="h-3" />
						</div>
					{/if}
				</div>
			</div>

			{#if statusMessage}
				<p class="w-full text-xs text-muted-foreground">{statusMessage}</p>
			{/if}
			{#if loadError}
				<p class="w-full text-sm text-destructive">Couldn't load the mutual graph: {loadError}</p>
			{/if}

			<ContextMenu.Root onOpenChange={(open) => !open && (contextMenuNodeId = null)}>
				<ContextMenu.Trigger>
					{#snippet child({ props })}
						<div
							{...props}
							bind:this={graphContainer}
							class="mt-3 h-[calc(100vh-260px)] min-h-[520px] w-full flex-1 rounded-lg bg-transparent"
							class:hidden={hasFetched && !isFetching && !graphReady}
						></div>
					{/snippet}
				</ContextMenu.Trigger>
				{#if contextMenuNodeId}
					<ContextMenu.Content class="min-w-40">
						<ContextMenu.Item
							onSelect={() => {
								if (contextMenuNodeId) userDialog.open(contextMenuNodeId);
								contextMenuNodeId = null;
							}}
						>
							<UserIcon class="size-4" />
							{m.dialog_avatar_actions_view_details()}
						</ContextMenu.Item>
						<ContextMenu.Separator />
						<ContextMenu.Item onSelect={handleNodeMenuRefresh}>
							<RefreshCw class="size-4" />
							{m.view_charts_mutual_friend_context_menu_refresh_mutuals()}
						</ContextMenu.Item>
						<ContextMenu.Separator />
						<ContextMenu.Item onSelect={handleNodeMenuHide}>
							<EyeOff class="size-4" />
							{m.view_charts_mutual_friend_context_menu_hide_friend()}
						</ContextMenu.Item>
					</ContextMenu.Content>
				{/if}
			</ContextMenu.Root>

			{#if hasFetched && !isFetching && !graphReady}
				<Empty.Root class="mt-3 w-full flex-1">
					<Empty.Header>
						<Empty.Description>{m.view_charts_mutual_friend_progress_no_relationships_discovered()}</Empty.Description>
					</Empty.Header>
				</Empty.Root>
			{/if}
		</div>

		<Dialog.Root bind:open={promptOpen}>
			<Dialog.Content>
				<Dialog.Header>
					<Dialog.Title>{m.view_charts_mutual_friend_tab_label()}</Dialog.Title>
					<Dialog.Description>{m.view_charts_mutual_friend_prompt_message()}</Dialog.Description>
				</Dialog.Header>
				<Dialog.Footer>
					<Button
						variant="outline"
						onclick={() => promptOpen = false}
					>{m.view_charts_mutual_friend_prompt_cancel()}</Button>

					<Button onclick={startFetch}>{m.view_charts_mutual_friend_prompt_confirm()}</Button>
				</Dialog.Footer>
			</Dialog.Content>
		</Dialog.Root>

		<Dialog.Root open={sharingPrompt !== null} onOpenChange={(open) => !open && answerSharing(false)}>
			<Dialog.Content>
				<Dialog.Header>
					<Dialog.Title>{m.view_charts_mutual_friend_enable_sharing_prompt_title()}</Dialog.Title>
					<Dialog.Description>{m.view_charts_mutual_friend_enable_sharing_prompt_message()}</Dialog.Description>
				</Dialog.Header>
				<Dialog.Footer>
					<Button variant="outline" onclick={() => answerSharing(false)}>{m.view_charts_mutual_friend_enable_sharing_prompt_cancel()}</Button>
					<Button onclick={() => answerSharing(true)}>{m.view_charts_mutual_friend_enable_sharing_prompt_confirm()}</Button>
				</Dialog.Footer>
			</Dialog.Content>
		</Dialog.Root>

		<Dialog.Root open={confirmNonFriendId !== null} onOpenChange={(open) => !open && (confirmNonFriendId = null)}>
			<Dialog.Content>
				<Dialog.Header>
					<Dialog.Title>{m.view_charts_mutual_friend_context_menu_confirm_non_friend_title()}</Dialog.Title>
					<Dialog.Description>{m.view_charts_mutual_friend_context_menu_confirm_non_friend_message()}</Dialog.Description>
				</Dialog.Header>
				<Dialog.Footer>
					<Button
						variant="outline"
						onclick={() => confirmNonFriendId = null}
					>{m.view_login_qr_cancel()}</Button>

					<Button
						onclick={() => {
							const id = confirmNonFriendId;
							confirmNonFriendId = null;
							if (id) refreshNode(id);
						}}>{m.dialog_alertdialog_confirm()}</Button
					>
				</Dialog.Footer>
			</Dialog.Content>
		</Dialog.Root>
	{/if}
</Tooltip.Provider>
