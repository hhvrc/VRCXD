<script lang="ts">
	import { AccountTags } from '#lib/favorites/account-tags.js';
	import { forgetLocalTags, isFavoriteSearch, parseTags, readTags, tagKey } from '#lib/favorites/custom-tags.js';
	import RefreshButton from '#lib/components/common/refresh-button.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { launchHandoff } from '#lib/instances/launch-handoff.svelte.js';
	import IconFrame from '#lib/components/cosmetics/icon-frame.svelte';
	import UserContextMenu from '#lib/components/common/user-context-menu.svelte';
	import { inviteToLocation, requestInvite, sendBoop } from '#lib/people/invites-api.js';
	import BoopDialog from '#lib/components/invite/boop-dialog.svelte';
	import { instanceDialogs, canOpenInGame, createAndSelfInvite, canInvite, selfInvite } from '#lib/instances/instance-launch.svelte.js';
	import { desktop } from '#lib/agent/desktop.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { nameColour } from '#lib/people/user-colour.js';
	import { onReconnect } from '#lib/api/live.svelte.js';
	import { untrack } from 'svelte';
	import ArrowUpDown from '@lucide/svelte/icons/arrow-up-down';
	import Copy from '@lucide/svelte/icons/copy';
	import Ellipsis from '@lucide/svelte/icons/ellipsis';
	import ImageIcon from '@lucide/svelte/icons/image';
	import MoreHorizontal from '@lucide/svelte/icons/ellipsis';
	import Plus from '@lucide/svelte/icons/plus';
	import RefreshCcw from '@lucide/svelte/icons/refresh-ccw';
	import UserIcon from '@lucide/svelte/icons/user';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import FavoriteButton from '#lib/components/favorites/favorite-button.svelte';
	import FavoritesTransfer from '#lib/components/favorites/favorites-transfer.svelte';
	import Location from '#lib/components/instance/location.svelte';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { notySettings } from '#lib/notifications/noty.svelte.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Progress } from '#lib/components/ui/progress/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Slider } from '#lib/components/ui/slider/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { accountPath, api, ApiError } from '#lib/api/client.js';
	import { copyOrSayFailed, copyText, toastError } from '#lib/helpers/feedback.js';
	import { avatarHref, imageSrc, worldHref } from '#lib/api/links.js';
	import type { Favorites } from '#lib/api/types.js';
	import {
		byPlayers,
		cardPadding as cardPaddingStyle,
		compareCards,
		defaultSelection,
		favoriteGrid,
		favoriteWindow,
		historyCards,
		localCard,
		remainingSelection,
		searchCards,
		selectionExists,
		toCard,
		type Card,
		type Favorite,
		type FavoriteKind,
		type HistoryEntry,
		type LocalFavorite,
		type LocalGroup,
		type Selection,
		type Slot
	} from '#lib/people/favorite-cards.js';
	import { findMissing, PacedRun } from '#lib/people/paced-checks.js';
	import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's FavoritesFriend, FavoritesWorld and FavoritesAvatar pages: VRChat's groups and
	// the local ones on the left, the chosen group's cards on the right.
	// The cards, their sort and search and the grid's sizing are favorite-cards.ts.
	let { type }: { type: FavoriteKind } = $props();

	const KEY = { friend: 'Friend', world: 'World', avatar: 'Avatar' }[untrack(() => type)];
	const TYPE_ENUM = { friend: 'Friend', world: 'World', avatar: 'Avatar' } as const;
	const VISIBILITIES = ['public', 'friends', 'private'] as const;
	const VISIBILITY_LABEL: Record<string, () => string> = {
		public: m.view_favorite_visibility_public,
		friends: m.view_favorite_visibility_friends,
		private: m.view_favorite_visibility_private
	};

	let favorites = $state.raw<Favorite[]>([]);
	let slots = $state.raw<Slot[]>([]);
	let localGroups = $state.raw<LocalGroup[]>([]);
	let localFavorites = $state.raw<LocalFavorite[]>([]);
	let loading = $state(false);
	let notice = $state('');
	let selected = $state<Selection | null>(null);
	let history = $state.raw<HistoryEntry[]>([]);
	let checking = $state<{ current: number; total: number } | null>(null);
	let search = $state('');
	let searchMode = $state<'name' | 'tag'>('name');
	// Shared with Settings > Interface > Sort Favorites by.
	const sortByDate = $derived(appearance.sortFavorites.value);
	// The original's world Players sort: not stored, and the counts are VRChat's current ones (upstream issue 674).
	let sortPlayers = $state(false);

	// Like FavoritesWorld, use known counts for local worlds. Only an explicit
	// local refresh walks those IDs, so sorting never sends the collection in a URL.
	let occupants = $state<Record<string, number>>({});
	let remoteIds: string[] = [];
	$effect(() => {
		void account;
		occupants = {};
		remoteIds = [];
		return cancelLocalRefresh;
	});
	$effect(() => {
		if (!account || !sortPlayers) return;
		let current = true;
		api.get<Record<string, number>>(`${base}/world-occupants`).then(
			(counts) => {
				if (!current) return;
				for (const id of remoteIds) delete occupants[id];
				remoteIds = Object.keys(counts);
				Object.assign(occupants, counts);
			},
			(err) => { if (current) notice = ApiError.from(err).message; }
		);
		return () => { current = false; };
	});
	let editMode = $state(false);
	let chosen = $state<string[]>([]);
	let creating = $state(false);
	let newGroup = $state('');
	let scale = $state(readSetting<number>(`VRCX_Favorites${KEY}CardScale`, 1));
	let spacing = $state(readSetting<number>(`VRCX_Favorites${KEY}CardSpacing`, 1));
	let panelWidth = $state(Math.min(360, readSetting<number>(`VRCX_Favorites${KEY}Splitter`, 260)));
	let confirming = $state<Confirming | undefined>();
	let boopFor = $state<Card | undefined>();
	let boopOpen = $state(false);
	let renaming = $state<{ title: string; value: string; save: (name: string) => Promise<unknown> } | undefined>();
	let editTarget = $state<string | undefined>();
	let editOpen = $state(false);
	let importOpen = $state(false);
	let importText = $state('');
	// A vrcx://import/<type>/... launch command opens the import with its text.
	$effect(() => {
		const pending = launchHandoff.import;
		if (!pending || pending.type !== type) return;
		launchHandoff.import = null;
		importText = pending.text;
		importOpen = true;
	});
	let exportOpen = $state(false);
	let currentLocation = $state<string | null>(null);

	const account = $derived(vrchatAuth.ownerUserId);
	const base = $derived(accountPath(account, '/favorites'));
	const tagsKey = $derived(tagKey(account, type));
	let customTags = $derived(readTags(tagsKey));
	let editor = $state<{ key: string; id: string; name: string; value: string; error: string }>();
	let savingTags = $state(false);
	const accountTags = new AccountTags();

	$effect(() => {
		if (!account) return;
		const key = tagsKey;
		const path = base;
		const kind = TYPE_ENUM[type];
		const refresh = async () => {
			try {
				const rows = await accountTags.load(path, kind, key);
				if (rows && key === tagsKey) customTags = rows;
			} catch (error) {
				if (key === tagsKey) notice = ApiError.from(error).message;
			}
		};
		void refresh();
		const stop = onReconnect(refresh);
		return () => {
			accountTags.cancel();
			stop();
		};
	});

	async function submitTags(event: SubmitEvent) {
		event.preventDefault();
		if (!editor || editor.key !== tagsKey || savingTags) return;
		const draft = editor;
		const tags = parseTags(draft.value);
		savingTags = true;
		try {
			await accountTags.save(base, TYPE_ENUM[type], draft.id, tags);
			try {
				forgetLocalTags(draft.key, draft.id);
			} catch (error) {
				notice = ApiError.from(error).message;
			}
			if (draft.key === tagsKey) customTags = accountTags.saved(customTags, draft.id, tags);
			if (editor === draft) editor = undefined;
		} catch (error) {
			draft.error = ApiError.from(error).message;
		} finally {
			savingTags = false;
		}
	}

	const searching = $derived(isFavoriteSearch(search));
	const hasSearchInput = $derived(search.trim().length > 0);
	const activeSlot = $derived(selected?.kind === 'remote' ? slots.find((s) => s.name === selected!.key) : undefined);
	const activeLocal = $derived(selected?.kind === 'local' ? selected.key : undefined);
	const historySelected = $derived(type === 'avatar' && selected?.kind === 'history');
	const avatarHistoryCards = $derived(historySelected ? historyCards(history, favorites) : []);

	const compare = $derived(compareCards({ sortPlayers, sortByDate, occupants }));
	const groupCards = $derived(activeSlot ? favorites.filter((f) => f.groupName === activeSlot.name).map(toCard).sort(compare) : []);
	const localCards = $derived(
		activeLocal !== undefined
			? localFavorites
					.filter((f) => f.groupName === activeLocal)
					.map((f) => localCard(f, type, favorites, sidebarData.friends))
					.sort((a, b) => (sortPlayers ? byPlayers(occupants)(a, b) : 0))
			: []
	);
	const foundCards = $derived(searching ? searchCards(search, searchMode, type, { localFavorites, favorites, friends: sidebarData.friends, customTags }, compare) : []);
	const cards = $derived(searching ? foundCards : activeSlot ? groupCards : historySelected ? avatarHistoryCards : localCards);
	const chosenIds = $derived(new Set(chosen));
	const allChosen = $derived(cards.length > 0 && cards.every((c) => chosenIds.has(c.id)));
	let gridWidth = $state(0);
	let gridHeight = $state(0);
	let gridScroll = $state(0);
	let viewport = $state<HTMLDivElement>();
	const grid = $derived(favoriteGrid(gridWidth, scale, spacing, cards.length, type));
	const visible = $derived(favoriteWindow(grid, gridScroll, gridHeight));

	// A live friend update can replace the cards without changing the user's search or group.
	$effect(() => {
		void selected;
		void search;
		void searchMode;
		if (viewport) viewport.scrollTop = 0;
		gridScroll = 0;
	});

	const cardPadding = $derived(cardPaddingStyle(scale, spacing));

	async function load() {
		if (!account) return;
		loading = true;
		try {
			const [list, locals, groups, remoteSlots] = await Promise.all([
				api.get<Favorites>(base, { type: TYPE_ENUM[type] }),
				api.get<LocalFavorite[]>(`${base}/local`, { type: TYPE_ENUM[type] }),
				api.get<LocalGroup[]>(`${base}/local/groups`, { type: TYPE_ENUM[type] }),
				api.get<Slot[]>(`${base}/slots`, { type: TYPE_ENUM[type] }).catch(() => undefined)
			]);
			favorites = list.favorites as Favorite[];
			localFavorites = locals;
			localGroups = groups;
			if (type === 'avatar') history = await api.get<HistoryEntry[]>(accountPath(account, '/avatar-history')).catch(() => []);
			slots = remoteSlots ?? list.groups.map((g) => ({ type: g.type, name: g.name, displayName: g.displayName || g.name, capacity: 0, count: list.favorites.filter((f) => f.groupName === g.name).length, visibility: g.visibility }));
			if (!selectionExists(selected, type, slots, localGroups)) {
				selected = defaultSelection(type, slots, localGroups, history.length);
				chosen = [];
			} else if (chosen.length) chosen = remainingSelection(chosen, cards);
		} catch (err) {
			notice = ApiError.from(err).message;
		} finally {
			loading = false;
		}
	}

	async function act(work: () => Promise<unknown>, done?: string) {
		notice = '';
		try {
			await work();
			if (done) notice = done;
		} catch (err) {
			notice = ApiError.from(err).message;
		}
		await changed();
	}

	// After a change here: the page's lists, and the sidebar's favorite groups, which don't come over
	// the live socket.
	function changed() {
		if (type === 'friend') sidebarData.favoritesChanged();
		return load();
	}

	function choose(kind: 'remote' | 'local' | 'history', key: string) {
		if (hasSearchInput) search = '';
		selected = { kind, key };
		chosen = [];
	}

	/** Renames or deletes a local group. The server changes the notification channels' own groups with it, so they are read again: the next save from this page sends them whole. */
	async function changeLocalGroup(work: () => Promise<unknown>) {
		await work();
		if (type === 'friend') void notySettings.load();
	}

	const refresh = () => act(() => api.post(`${base}/refresh`, {}));

	function renameRemote(slot: Slot) {
		renaming = {
			title: m.prompt_change_favorite_group_name_header(),
			value: slot.displayName,
			save: (name) => act(() => api.put(`${base}/groups/${slot.type}/${slot.name}`, { displayName: name }), m.prompt_change_favorite_group_name_message_success())
		};
	}

	const setVisibility = (slot: Slot, visibility: string) =>
		act(() => api.put(`${base}/groups/${slot.type}/${slot.name}`, { visibility }), 'Group visibility updated');

	function clearRemote(slot: Slot) {
		confirming = { get description() { return m.confirm_clear_group(); }, destructive: true, run: () => act(() => api.delete(`${base}/groups/${slot.type}/${slot.name}`)) };
	}

	function renameLocal(name: string) {
		renaming = {
			title: m.prompt_local_favorite_group_rename_header(),
			value: name,
			save: (next) => {
				if (selected?.kind === 'local' && selected.key === name) selected = { kind: 'local', key: next };
				return act(() => changeLocalGroup(() => api.put(`${base}/local/groups`, { type: TYPE_ENUM[type], name, newName: next })), m.prompt_change_favorite_group_name_message_success());
			}
		};
	}

	function deleteLocal(name: string) {
		confirming = {
			get description() { return m.confirm_delete_group({ name }); },
			destructive: true,
			run: () => {
				if (selected?.kind === 'local' && selected.key === name) selected = null;
				return act(() => changeLocalGroup(() => api.delete(`${base}/local/groups`, { type: TYPE_ENUM[type], name })));
			}
		};
	}

	function clearHistory() {
		confirming = {
			get description() { return m.confirm_clear_avatar_history(); },
			destructive: true,
			run: () => act(() => api.delete(accountPath(account, '/avatar-history')))
		};
	}

	// The original's local Refresh: each local favorite fetched from VRChat again, one a second, until
	// done or cancelled; the server stores what it gets.
	let refreshingLocal = $state(false);
	let refreshToken: PacedRun | null = null;

	async function refreshLocal() {
		if (refreshingLocal) return;
		refreshingLocal = true;
		const token = new PacedRun();
		refreshToken = token;
		try {
			const ids = [...new Set(localFavorites.map((f) => f.targetId))];
			await token.each(ids, async (id) => {
				const result = await api.post<{ occupants?: number | null }>(`${base}/local/refresh?type=${TYPE_ENUM[type]}&targetId=${encodeURIComponent(id)}`, {}).catch(() => undefined);
				if (token.cancelled || !result || type !== 'world') return;
				if (result.occupants == null) delete occupants[id];
				else occupants[id] = result.occupants;
			}, 1000);
		} finally {
			if (refreshToken === token) {
				refreshToken = null;
				refreshingLocal = false;
			}
		}
		if (!token.cancelled) await load();
	}

	function cancelLocalRefresh() {
		if (!refreshToken) return;
		refreshToken.cancel();
		refreshToken = null;
		refreshingLocal = false;
	}

	/** The original's checkInvalidLocalAvatars: ask VRChat for each avatar in the group, half a second apart. */
	function checkInvalid(group: string) {
		confirming = {
			get title() { return m.view_favorite_avatars_check_invalid(); },
			get description() { return m.view_favorite_avatars_check_description(); },
			run: async () => {
				confirming = undefined;
				const ids = localFavorites.filter((f) => f.groupName === group).map((f) => f.targetId);
				checking = { current: 0, total: ids.length };
				let invalid: string[];
				try {
					invalid = await findMissing(
						ids,
						async (id) => (await api.get<{ exists: boolean }>(accountPath(account, `/avatars/${encodeURIComponent(id)}/exists`)).catch(() => ({ exists: false }))).exists,
						(current, total) => (checking = { current, total })
					);
				} finally {
					checking = null;
				}
				if (!invalid.length) {
					notice = m.view_favorite_avatars_no_invalid_found();
					return;
				}
				const list = invalid.join('\n');
				confirming = {
					get title() { return m.view_favorite_avatars_confirm_delete_invalid(); },
					get description() { return `${m.view_favorite_avatars_confirm_delete_description({ count: invalid.length })}\n\n${m.view_favorite_avatars_removed_list_header()}\n${list}`; },
					destructive: true,
					get cancelText() { return m.view_favorite_avatars_copy_removed_ids(); },
					oncancel: async () => {
						notice = (await copyOrSayFailed(list))
							? `${m.view_favorite_avatars_copied_ids()}. ${m.view_favorite_avatars_delete_cancelled()}`
							: m.view_favorite_avatars_delete_cancelled();
					},
					run: () =>
						act(async () => {
							confirming = undefined;
							for (const id of invalid) await api.delete(`${base}/local`, { type: 'Avatar', targetId: id, group });
						}, m.view_favorite_avatars_delete_summary({ removed: invalid.length }))
				};
			}
		};
	}

	async function createLocal() {
		const name = newGroup.trim();
		creating = false;
		newGroup = '';
		if (!name) return;
		await act(() => api.post(`${base}/local/groups`, { type: TYPE_ENUM[type], name }));
		selected = { kind: 'local', key: name };
	}

	function editFavorite(card: Card) {
		editTarget = card.id;
		editOpen = true;
	}

	function removeOne(card: Card) {
		const groups = card.localGroups;
		if (groups && groups.length !== 1) return editFavorite(card);
		return act(() => groups
			? api.delete(`${base}/local`, { type: TYPE_ENUM[type], targetId: card.id, group: groups[0] })
			: api.delete(`${base}/${encodeURIComponent(card.id)}`));
	}

	function bulkUnfavorite() {
		const ids = [...chosen];
		if (!ids.length) return;
		const group = activeLocal;
		const path = base;
		const kind = TYPE_ENUM[type];
		confirming = {
			get title() { return m.confirm_bulk_unfavorite_title({ count: ids.length }); },
			get description() { return m.confirm_bulk_unfavorite({ count: ids.length }); },
			destructive: true,
			run: () => {
				confirming = undefined;
				return act(async () => {
					const removed = new Set<string>();
					try {
						for (const id of ids) {
							if (group !== undefined) await api.delete(`${path}/local`, { type: kind, targetId: id, group });
							else await api.delete(`${path}/${encodeURIComponent(id)}`);
							removed.add(id);
						}
						editMode = false;
					} finally {
						// A retry must not repeat successful deletions even if the reload also fails.
						chosen = chosen.filter((id) => !removed.has(id));
					}
				});
			}
		};
	}

	function copyChosen() {
		if (!chosen.length) return;
		importText = chosen.map((id) => `${id}\n`).join('');
		importOpen = true;
	}

	function setScale(value: number) {
		scale = value;
		storeSetting(`VRCX_Favorites${KEY}CardScale`, value);
	}
	function setSpacing(value: number) {
		spacing = value;
		storeSetting(`VRCX_Favorites${KEY}CardSpacing`, value);
	}
	function setSort(value: string) {
		if (value === 'players') {
			sortPlayers = true;
			return;
		}
		sortPlayers = false;
		appearance.sortFavorites.value = value === 'date';
	}

	function startDrag(event: PointerEvent) {
		const startX = event.clientX;
		const start = panelWidth;
		// The original's splitter stops at 360px.
		const move = (e: PointerEvent) => (panelWidth = Math.min(360, Math.max(0, start + e.clientX - startX)));
		const up = () => {
			window.removeEventListener('pointermove', move);
			window.removeEventListener('pointerup', up);
			storeSetting(`VRCX_Favorites${KEY}Splitter`, panelWidth);
		};
		window.addEventListener('pointermove', move);
		window.addEventListener('pointerup', up);
	}

	function openCard(card: Card) {
		if (type === 'friend') userDialog.open(card.id);
		else window.location.href = type === 'world' ? worldHref(card.id) : avatarHref(card.id);
	}

	function friendAction(work: () => Promise<unknown>, done: string) {
		act(work, done);
	}

	$effect(() => {
		if (!account) return;
		void type;
		untrack(load);
		api.get<{ currentLocation?: string | null }>(accountPath(account, '/instances/options')).then(
			(data) => (currentLocation = data.currentLocation ?? null),
			() => (currentLocation = null)
		);
	});

	$effect(() => {
		if (searching && editMode) editMode = false;
	});
	$effect(() => {
		if (!editMode) chosen = [];
	});
</script>

{#snippet empty(text = 'No data')}
	<div class="flex h-full items-center justify-center py-3 text-compact text-muted-foreground">{text}</div>
{/snippet}

{#snippet groupMenu(items: { label: string; run: () => void; destructive?: boolean }[], slot?: Slot)}
	<DropdownMenu.Root>
		<DropdownMenu.Trigger>
			{#snippet child({ props })}
				<Button {...props} class="rounded-full" variant="ghost" size="icon-sm" aria-label={m.nav_tooltip_manage()} onclick={(e: MouseEvent) => e.stopPropagation()}><MoreHorizontal /></Button>
			{/snippet}
		</DropdownMenu.Trigger>
		<DropdownMenu.Content side="right" class="w-55">
			{#each items.filter((i) => !i.destructive) as item (item.label)}<DropdownMenu.Item onclick={item.run}>{item.label}</DropdownMenu.Item>{/each}
			{#if slot}
				<DropdownMenu.Sub>
					<DropdownMenu.SubTrigger>{m.view_favorite_visibility_tooltip()}</DropdownMenu.SubTrigger>
					<DropdownMenu.SubContent class="w-45">
						{#each VISIBILITIES as visibility (visibility)}
							<DropdownMenu.CheckboxItem checked={slot.visibility === visibility} onSelect={() => setVisibility(slot, visibility)}>{VISIBILITY_LABEL[visibility]()}</DropdownMenu.CheckboxItem>
						{/each}
					</DropdownMenu.SubContent>
				</DropdownMenu.Sub>
			{/if}
			{#each items.filter((i) => i.destructive) as item (item.label)}<DropdownMenu.Item variant="destructive" onclick={item.run}>{item.label}</DropdownMenu.Item>{/each}
		</DropdownMenu.Content>
	</DropdownMenu.Root>
{/snippet}

{#snippet cardMenu(card: Card, M: typeof DropdownMenu | typeof ContextMenu)}
	{@const f = card.favorite}
	{@const missing = !f || f.missing || f.targetName === f.targetId || f.targetName === '???'}
	<M.Item onclick={() => openCard(card)}>{m.view_charts_mutual_friend_context_menu_view_details()}</M.Item>
	{#if !historySelected || searching}
		<M.Item onclick={() => (editor = { key: tagsKey, id: card.id, name: card.name, value: customTags.get(card.id)?.join(', ') ?? '', error: '' })}>{m.view_favorite_edit_tags()}</M.Item>
	{/if}
	{#if type === 'world' && !missing}
		<!-- The original's WorldActionMenuItems on a favorite world. -->
		<M.Separator />
		<M.Item onclick={() => (instanceDialogs.newInstance = { worldId: card.id })}>{m.dialog_new_instance_header()}</M.Item>
		<M.Item onclick={() => createAndSelfInvite(card.id).catch(toastError)}>{canOpenInGame() ? 'New Instance and Open In-game' : 'New Instance and Self Invite'}</M.Item>
	{/if}
	{#if type === 'friend' && f}
		{@const L = f.location ?? ''}
		{@const realLocation = L.startsWith('wrld_')}
		{#if f.state === 'online'}<M.Item onclick={() => friendAction(() => requestInvite(card.id), m.message_user_request_invite_sent())}>{m.view_notification_filters_requestInvite()}</M.Item>{/if}
		{#if desktop.gameRunning}
			<M.Item
				disabled={!currentLocation || !canInvite(currentLocation, account, currentLocation)}
				onclick={() => {
					const location = currentLocation;
					if (location) friendAction(() => inviteToLocation(card.id, location), m.message_invite_sent());
				}}
				>{m.view_notification_actions_invite()}</M.Item
			>
		{/if}
		<M.Item
			disabled={!sidebarData.me?.isBoopingEnabled}
			onclick={() => {
				boopFor = card;
				boopOpen = true;
			}}>{m.dialog_user_actions_send_boop()}</M.Item
		>
		{#if f.state === 'online' && realLocation}
			<M.Separator />
			<M.Item disabled={!canInvite(L, account, currentLocation)} onclick={() => (instanceDialogs.launch = { location: L })}>{m.dialog_launch_header()}</M.Item>
			<M.Item disabled={!canInvite(L, account, currentLocation)} onclick={() => friendAction(() => selfInvite(L), m.message_invite_self_sent())}>{m.dialog_user_info_self_invite_tooltip()}</M.Item>
		{/if}
	{/if}
	<!-- The original's canSelectAvatar: local favorites always, else not deleted and not private; never the one worn. -->
	{#if type === 'avatar' && f && (card.localGroups || card.history || (!f.missing && f.releaseStatus !== 'private'))}
		<M.Item
			disabled={card.history?.isCurrent || (!!sidebarData.me?.currentAvatar && sidebarData.me.currentAvatar === card.id)}
			onclick={() => (confirming = { get description() { return m.confirm_select_avatar(); }, run: () => act(() => api.post(accountPath(account, `/avatars/${encodeURIComponent(card.id)}/select`), {}), m.message_avatar_selected()) })}
			>{m.view_favorite_select_avatar_tooltip()}</M.Item
		>
	{/if}
	<M.Separator />
	<M.Item
		onclick={() => editFavorite(card)}>{m.view_favorite_edit_favorite_tooltip()}</M.Item
	>
	{#if !card.history}<M.Item variant="destructive" onclick={() => removeOne(card)}>{card.localGroups ? m.view_favorite_delete_tooltip() : m.view_favorite_unfavorite_tooltip()}</M.Item>{/if}
{/snippet}

{#snippet cardView(card: Card)}
	<!-- The original's right-click menus on favorite cards (upstream issue 716): friends get the full user
	     menu with Edit Favorite and Delete appended, worlds and avatars the button's actions. -->
	{#if type === 'friend' && !editMode}
		<UserContextMenu userId={card.id} name={card.name} state={card.favorite?.state ?? ''} location={card.favorite?.location ?? ''}>
			{@render cardBody(card, {})}
			{#snippet append(M)}
				<M.Separator />
				<M.Item
					onSelect={() => editFavorite(card)}>{m.view_favorite_edit_favorite_tooltip()}</M.Item
				>
				<M.Item variant="destructive" onSelect={() => removeOne(card)}>{card.localGroups ? m.view_favorite_delete_tooltip() : m.view_favorite_unfavorite_tooltip()}</M.Item>
			{/snippet}
		</UserContextMenu>
	{:else}
		<ContextMenu.Root>
			<ContextMenu.Trigger>
				{#snippet child({ props })}{@render cardBody(card, props)}{/snippet}
			</ContextMenu.Trigger>
			{#if !editMode}<ContextMenu.Content>{@render cardMenu(card, ContextMenu)}</ContextMenu.Content>{/if}
		</ContextMenu.Root>
	{/if}
{/snippet}

{#snippet cardBody(card: Card, props: Record<string, unknown>)}
	{@const f = card.favorite}
	{@const missing = !f || f.missing || f.targetName === f.targetId || f.targetName === '???'}
	{@const isPrivate = type !== 'friend' && f?.releaseStatus === 'private'}
	{@const known = type === 'friend' ? sidebarData.friends.find((x) => x.userId === card.id) : undefined}
	<div
		{...props}
		class={['flex h-full min-w-0 cursor-pointer items-center rounded-lg border hover:bg-muted', chosenIds.has(card.id) && 'border-primary']}
		style={cardPadding}
		role="button"
		tabindex="0"
		onclick={() => openCard(card)}
		onkeydown={(e) => e.key === 'Enter' && openCard(card)}
	>
		{#if type === 'friend'}
			<div class="relative shrink-0" style="width: {40 * scale}px; height: {40 * scale}px">
				<Avatar.Root class="size-full">
					<Avatar.Image src={imageSrc(card.image)} loading="lazy" />
					<Avatar.Fallback><UserIcon class="size-4 text-muted-foreground" /></Avatar.Fallback>
				</Avatar.Root>
				<IconFrame iconFrame={known?.iconFrame} />
			</div>
		{:else if card.image}
			<img src={imageSrc(card.image)} alt="" loading="lazy" class="shrink-0 rounded-md object-cover" style="width: {64 * scale}px; height: {48 * scale}px" />
		{:else}
			<div class="flex shrink-0 items-center justify-center rounded-md bg-muted" style="width: {64 * scale}px; height: {48 * scale}px"><ImageIcon class="size-4 text-muted-foreground" /></div>
		{/if}
		<div class="min-w-0 flex-1" style="font-size: {13 * scale}px">
			<!-- The original colours a favorite friend's name when it knows the user. -->
			<div class="flex items-center gap-1">
				<div class="truncate font-medium" style:color={known ? nameColour(known, appearance.isDarkMode) : undefined}>{card.name}</div>
				{#if customTags.has(card.id)}
					{@const labels = customTags.get(card.id)!.map((tag) => `#${tag}`).join(' ')}
					<span class="max-w-1/2 shrink-0 truncate rounded bg-muted px-1 text-2xs text-muted-foreground" title={labels}>{labels}</span>
				{/if}
			</div>
			<div class="truncate text-xs text-muted-foreground">
				{#if type === 'friend'}
					{#if f?.location && f.location !== 'offline'}<Location location={f.location} traveling={f.travelingToLocation ?? undefined} link={false} />{:else}{f?.statusDescription ?? (missing ? card.id : '')}{/if}
				{:else}
					{f?.authorName ?? (missing ? card.id : '')}
					{#if type === 'world' && occupants[card.id] != null} ({occupants[card.id]}){/if}
					{#if isPrivate}<span class="ml-1 text-destructive">{m.view_favorite_private()}</span>{/if}
					{#if missing}<span class="ml-1">{m.view_favorite_unavailable_tooltip()}</span>{/if}
				{/if}
			</div>
		</div>
		{#if missing || isPrivate}
			<Tooltip.Root delayDuration={0}>
				<Tooltip.Trigger
					class="shrink-0 rounded p-1 text-muted-foreground hover:text-foreground"
					aria-label={m.dialog_user_info_copy_id()}
					onkeydown={(event) => event.stopPropagation()}
					onclick={(event) => {
						event.stopPropagation();
						void copyText(card.id);
					}}
				><Copy class="size-4" /></Tooltip.Trigger>
				<Tooltip.Content class="max-w-[90vw] break-all">{card.id}</Tooltip.Content>
			</Tooltip.Root>
		{/if}
		{#if editMode && !searching}
			<span role="presentation" onclick={(e) => e.stopPropagation()} onkeydown={(e) => e.stopPropagation()}>
				<Checkbox checked={chosenIds.has(card.id)} onCheckedChange={(v) => (chosen = v ? [...chosen, card.id] : chosen.filter((id) => id !== card.id))} />
			</span>
		{:else}
			<DropdownMenu.Root>
				<DropdownMenu.Trigger>
					{#snippet child({ props })}
						<Button {...props} size="icon-sm" variant="ghost" class="shrink-0 rounded-full" aria-label={m.nav_tooltip_manage()} onclick={(e: MouseEvent) => e.stopPropagation()}><MoreHorizontal class="h-4 w-4" /></Button>
					{/snippet}
				</DropdownMenu.Trigger>
				<DropdownMenu.Content align="end">{@render cardMenu(card, DropdownMenu)}</DropdownMenu.Content>
			</DropdownMenu.Root>
		{/if}
	</div>
{/snippet}

<Tooltip.Provider>
	{#if !account}
		<LoginRequired>{m.view_favorite_login()}</LoginRequired>
	{:else}
		<div class="flex h-full min-h-0 flex-col pb-0">
			<div class="mb-3 flex flex-wrap items-center justify-between gap-3">
				<Select.Root type="single" value={sortPlayers ? 'players' : sortByDate ? 'date' : 'name'} onValueChange={setSort}>
					<Select.Trigger size="sm" class="min-w-50">
						<span class="flex items-center gap-2"><ArrowUpDown class="h-4 w-4" />{sortPlayers ? 'Players' : sortByDate ? 'Sort by date' : 'Sort alphabetically'}</span>
					</Select.Trigger>
					<Select.Content>
						<Select.Item value="name">Sort alphabetically</Select.Item>
						<Select.Item value="date">Sort by date</Select.Item>
						{#if type === 'world'}<Select.Item value="players">{m.view_settings_appearance_appearance_sort_favorite_by_players()}</Select.Item>{/if}
					</Select.Content>
				</Select.Root>
				<div class="flex flex-1 items-center gap-2">
					<div class="relative flex-1">
						<Input bind:value={search} class="h-8" placeholder={type === 'world' && searchMode === 'tag' ? 'Search by Tag' : 'Search'} />
						{#if type === 'world'}
							<div class="absolute top-1/2 right-1 flex -translate-y-1/2 gap-0.5">
								{#each [['name', 'Name'], ['tag', 'Tag']] as [value, label] (value)}
									<button type="button" class={['h-5 rounded border px-1.5 text-2xs', searchMode === value ? 'bg-muted' : '']} onclick={() => (searchMode = value as 'name' | 'tag')}>{label}</button>
								{/each}
							</div>
						{/if}
					</div>
					<DropdownMenu.Root>
						<DropdownMenu.Trigger>
							{#snippet child({ props })}
								<Button {...props} class="rounded-full" size="icon-sm" variant="ghost" aria-label="More"><Ellipsis /></Button>
							{/snippet}
						</DropdownMenu.Trigger>
						<DropdownMenu.Content class="p-2">
							<div class="min-w-55 cursor-default px-4 pt-3 pb-2">
								<div class="mb-2 flex items-center justify-between text-compact font-semibold"><span>{m.view_friends_locations_scale()}</span><span class="text-xs">{Math.round(scale * 100)}%</span></div>
								<Slider type="single" class="px-1 pb-1" value={scale} min={0.6} max={1} step={0.01} onValueChange={setScale} />
							</div>
							<div class="min-w-55 cursor-default px-4 pt-3 pb-2">
								<div class="mb-2 flex items-center justify-between text-compact font-semibold"><span>{m.view_friends_locations_spacing()}</span><span class="text-xs">{Math.round(spacing * 100)}%</span></div>
								<Slider type="single" class="px-1 pb-1" value={spacing} min={0.5} max={1.5} step={0.05} onValueChange={setSpacing} />
							</div>
							<DropdownMenu.Separator />
							<DropdownMenu.Item onclick={() => (importOpen = true)}>{m.view_favorite_import()}</DropdownMenu.Item>
							<DropdownMenu.Item onclick={() => (exportOpen = true)}>{m.view_favorite_export()}</DropdownMenu.Item>
						</DropdownMenu.Content>
					</DropdownMenu.Root>
				</div>
			</div>
			{#if notice}<p class="mb-2 text-sm text-muted-foreground">{notice}</p>{/if}
			{#if checking}
				<div class="mb-2 flex max-w-sm flex-col gap-2 rounded-md border p-3">
					<div class="text-sm font-medium">Checking avatar ({checking.current}/{checking.total})...</div>
					<Progress value={checking.total ? Math.floor((checking.current / checking.total) * 100) : 0} class="h-2 w-full" />
				</div>
			{/if}

			<div class="flex min-h-0 flex-1">
				<div class="flex h-full shrink-0 flex-col gap-3 overflow-auto pr-2" style="width: {panelWidth}px">
					<div class="flex flex-col gap-2">
						<div class="mb-2 flex items-center justify-between text-sm font-semibold">
							<span>{m.view_favorite_worlds_vrchat_favorites()}</span>
							<RefreshButton label={m.view_favorite_refresh_favorites_tooltip()} hint="tooltip" {loading} onclick={refresh} />
						</div>
						{#each slots as slot (slot.name)}
							<div
								class={['cursor-pointer rounded-lg border p-2.5 hover:shadow-sm', !hasSearchInput && selected?.kind === 'remote' && selected.key === slot.name ? 'border-primary bg-muted' : 'hover:bg-muted/50']}
								role="button"
								tabindex="0"
								onclick={() => choose('remote', slot.name)}
								onkeydown={(e) => e.key === 'Enter' && choose('remote', slot.name)}
							>
								<div class="mb-1 flex items-start justify-between text-compact">
									<span class="font-semibold">{slot.displayName}</span>
									<span class="text-xs">{slot.count}/{slot.capacity}</span>
								</div>
								<div class="flex items-center justify-between gap-2">
									<span class="text-2xs text-muted-foreground">{VISIBILITY_LABEL[slot.visibility]?.() ?? slot.visibility}</span>
									{@render groupMenu([{ get label() { return m.view_favorite_rename_tooltip(); }, run: () => renameRemote(slot) }, { get label() { return m.view_favorite_clear(); }, run: () => clearRemote(slot), destructive: true }], slot)}
								</div>
							</div>
						{:else}
							{@render empty()}
						{/each}
					</div>
					<div class="flex flex-col gap-2">
						<div class="mb-2 flex items-center justify-between text-sm font-semibold">
							<span>{m.view_favorite_worlds_local_favorites()}</span>
							{#if refreshingLocal}
								<Button size="sm" variant="ghost" onclick={cancelLocalRefresh}><Spinner /> {m.view_favorite_worlds_cancel_refresh()}</Button>
							{:else}
								<Button class="rounded-full" size="icon-sm" variant="ghost" aria-label={m.view_profile_refresh_tooltip()} onclick={refreshLocal}><RefreshCcw /></Button>
							{/if}
						</div>
						{#if sortPlayers && !refreshingLocal && localFavorites.some((f) => occupants[f.targetId] == null)}
							<p class="text-xs text-muted-foreground">{m.view_favorite_worlds_refresh_players()}</p>
						{/if}
						{#each localGroups as group (group.name)}
							<div
								class={['cursor-pointer rounded-lg border p-2.5 hover:shadow-sm', !hasSearchInput && selected?.kind === 'local' && selected.key === group.name ? 'border-primary bg-muted' : 'hover:bg-muted/50']}
								role="button"
								tabindex="0"
								onclick={() => choose('local', group.name)}
								onkeydown={(e) => e.key === 'Enter' && choose('local', group.name)}
							>
								<div class="flex items-start justify-between text-compact">
									<span class="font-semibold">{group.name}</span>
									<div class="flex flex-col items-center">
										<span class="text-xs">{group.count}</span>
										{@render groupMenu([
											{ get label() { return m.view_favorite_rename_tooltip(); }, run: () => renameLocal(group.name) },
											...(type === 'avatar' ? [{ get label() { return m.view_favorite_avatars_check_invalid(); }, run: () => checkInvalid(group.name) }] : []),
											{ get label() { return m.view_favorite_delete_tooltip(); }, run: () => deleteLocal(group.name), destructive: true }
										])}
									</div>
								</div>
							</div>
						{:else}
							{@render empty()}
						{/each}
						{#if type === 'avatar'}
							<div class="mt-1 mb-1 flex items-center justify-between text-sm font-semibold"><span>{m.view_favorite_avatars_local_history()}</span></div>
							<div
								class={['cursor-pointer rounded-lg border p-2.5 hover:shadow-sm', !hasSearchInput && selected?.kind === 'history' ? 'border-primary bg-muted' : 'hover:bg-muted/50']}
								role="button"
								tabindex="0"
								onclick={() => choose('history', 'local-history')}
								onkeydown={(e) => e.key === 'Enter' && choose('history', 'local-history')}
							>
								<div class="flex items-start justify-between text-compact">
									<span class="font-semibold">{m.view_favorite_avatars_local_history()}</span>
									<div class="flex flex-col items-center">
										<span class="text-xs">{history.length}/100</span>
										{@render groupMenu([{ get label() { return m.view_favorite_clear(); }, run: clearHistory, destructive: true }])}
									</div>
								</div>
							</div>
						{/if}
						{#if creating}
							<!-- svelte-ignore a11y_autofocus -->
							<Input
								bind:value={newGroup}
								class="h-8 w-full"
								placeholder={m.view_favorite_worlds_new_group()}
								autofocus
								onkeyup={(e: KeyboardEvent) => (e.key === 'Enter' ? createLocal() : e.key === 'Escape' && (creating = false))}
								onblur={() => (creating = false)}
							/>
						{:else}
							<button type="button" class="flex cursor-pointer items-center justify-center gap-2 rounded-lg border border-dashed p-2.5 text-sm hover:bg-muted/50" onclick={() => (creating = true)}>
								<Plus class="size-4" /><span>{m.view_favorite_worlds_new_group()}</span>
							</button>
						{/if}
					</div>
				</div>
				<div role="separator" aria-orientation="vertical" tabindex="-1" class="w-1.5 shrink-0 cursor-col-resize bg-border/40 hover:bg-border" onpointerdown={startDrag}></div>
				<div class="flex h-full min-h-0 min-w-0 flex-1 flex-col pl-6.5">
					<div class="mb-3 flex items-center justify-between gap-3">
						<div class="flex flex-col gap-0.5 pl-0.5 text-base font-semibold">
							{#if searching}<span>{m.view_favorite_worlds_search()}</span>
							{:else if activeSlot}<span>{activeSlot.displayName} <small class="text-xs font-normal">{activeSlot.count}/{activeSlot.capacity}</small></span>
							{:else if historySelected}<span>{m.view_favorite_avatars_local_history()} <small class="text-xs font-normal">{history.length}/100</small></span>
							{:else if activeLocal !== undefined}<span>{activeLocal} <small class="text-xs font-normal">{localCards.length}</small></span>
							{:else}<span>{m.view_favorite_avatars_no_group_selected()}</span>{/if}
						</div>
						<div class="flex items-center gap-2 text-compact">
							<span>{m.view_favorite_edit_mode()}</span>
							<Switch bind:checked={editMode} disabled={searching || historySelected || (!activeSlot && activeLocal === undefined)} aria-label={m.view_favorite_edit_mode()} />
						</div>
					</div>
					{#if editMode && !searching}
						<div class="mb-3 flex flex-wrap justify-end gap-2">
							<Button size="sm" variant="outline" onclick={() => (chosen = allChosen ? [] : cards.map((c) => c.id))}>{allChosen ? 'Deselect All' : 'Select All'}</Button>
							<Button size="sm" variant="secondary" disabled={!chosen.length} onclick={() => (chosen = [])}>{m.view_favorite_clear()}</Button>
							{#if activeLocal === undefined}<Button size="sm" variant="outline" disabled={!chosen.length} onclick={copyChosen}>{m.view_favorite_copy()}</Button>{/if}
							<Button size="sm" variant="outline" disabled={!chosen.length} onclick={bulkUnfavorite}>{m.view_favorite_bulk_unfavorite()}</Button>
						</div>
					{/if}
					<div data-favorites-grid class="min-h-0 flex-1 overflow-auto pr-2" bind:this={viewport} bind:clientHeight={gridHeight} onscroll={(event) => gridScroll = event.currentTarget.scrollTop}>
						{#if !searching && !activeSlot && !historySelected && activeLocal === undefined}
							{@render empty('No Group Selected')}
						{:else if cards.length}
							<div class="relative" bind:clientWidth={gridWidth} style:height="{grid.height}px">
								<div class="absolute inset-x-0 grid" style={grid.style} style:top="{visible.top}px" style:grid-auto-rows="{grid.rowHeight}px">
									{#each cards.slice(visible.start, visible.end) as card (card.id)}{@render cardView(card)}{/each}
								</div>
							</div>
						{:else}
							{@render empty(searching ? 'No matching records found' : 'No data')}
						{/if}
					</div>
				</div>
			</div>
		</div>
	{/if}
</Tooltip.Provider>

{#if editTarget}
	<FavoriteButton type={type} targetId={editTarget} showButton={false} bind:open={editOpen} onchange={changed} />
{/if}

<Dialog.Root open={editor?.key === tagsKey} onOpenChange={(open) => !open && (editor = undefined)}>
	<Dialog.Content>
		{#if editor && editor.key === tagsKey}
			<Dialog.Header>
				<Dialog.Title>{m.view_favorite_edit_tags()} · {editor.name}</Dialog.Title>
				<Dialog.Description>{m.view_favorite_tag_help()}</Dialog.Description>
			</Dialog.Header>
			<form class="grid gap-3" onsubmit={submitTags}>
				<p class="text-sm text-muted-foreground">{m.view_favorite_tags_account()}</p>
				<Input aria-label={m.view_favorite_edit_tags()} bind:value={editor.value} disabled={savingTags} />
				{#if editor.error}<p role="alert" class="text-sm text-destructive">{editor.error}</p>{/if}
				<Dialog.Footer>
					<Button type="button" variant="secondary" onclick={() => (editor = undefined)}>{m.view_login_qr_cancel()}</Button>
					<Button type="submit" disabled={savingTags}>{m.dashboard_actions_save()}</Button>
				</Dialog.Footer>
			</form>
		{/if}
	</Dialog.Content>
</Dialog.Root>

<Dialog.Root open={!!renaming} onOpenChange={(open) => !open && (renaming = undefined)}>
	<Dialog.Content class="bg-background sm:max-w-md" showCloseButton={false}>
		{#if renaming}
			{@const r = renaming}
			<Dialog.Header><Dialog.Title>{r.title}</Dialog.Title></Dialog.Header>
			<p class="text-sm">{m.prompt_change_favorite_group_name_description()}</p>
			<Input bind:value={r.value} />
			{#if !/\S+/.test(r.value)}<p class="text-xs text-destructive">{m.prompt_backup_name_input_error()}</p>{/if}
			<Dialog.Footer>
				<Button variant="secondary" onclick={() => (renaming = undefined)}>{m.view_login_qr_cancel()}</Button>
				<Button
					disabled={!/\S+/.test(r.value)}
					onclick={() => {
						const { save, value } = r;
						renaming = undefined;
						save(value.trim());
					}}>{m.prompt_change_favorite_group_name_change()}</Button
				>
			</Dialog.Footer>
		{/if}
	</Dialog.Content>
</Dialog.Root>

<FavoritesTransfer {type} {account} {slots} {localGroups} {favorites} {localFavorites} bind:importOpen bind:importText bind:exportOpen onchange={changed} />

<ActionDialogs bind:confirming />
{#if boopFor}
	{@const target = boopFor}
	<BoopDialog bind:open={boopOpen} name={target.name} onsend={(emoji) => friendAction(() => sendBoop(target.id, emoji), m.message_boop_sent())} />
{/if}
