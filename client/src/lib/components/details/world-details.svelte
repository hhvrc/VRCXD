<script lang="ts">
	import LoadFallback from '#lib/components/details/load-fallback.svelte';
	import { openItem } from '#lib/helpers/open-item.svelte.js';
	import { m } from '#lib/paraglide/messages.js';
	import { clock } from '#lib/helpers/clock.svelte.js';
	import InstanceCategory from '#lib/components/instance/instance-category.svelte';
	import InstanceCreator from '#lib/components/instance/instance-creator.svelte';
	import InstanceGroup from '#lib/components/instance/instance-group.svelte';
	import InstanceName from '#lib/components/instance/instance-name.svelte';
	import InstanceUserList from '#lib/components/instance/instance-user-list.svelte';
	import { isInstanceCreator } from '#lib/instances/instance-name.js';
	import { openExternalLink } from '#lib/nav/external-link.svelte.js';
	import { WorldDetails } from '#lib/worlds/world-details.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { onItemChanged } from '#lib/api/live.svelte.js';
	import PreviousInstanceInfo from '#lib/components/instance/previous-instance-info.svelte';
	import PreviousInstancesDialog from '#lib/components/instance/previous-instances-dialog.svelte';
	import FavoriteButton from '#lib/components/favorites/favorite-button.svelte';
	import { BundleCache } from '#lib/agent/bundle-cache.svelte.js';
	import { desktop } from '#lib/agent/desktop.svelte.js';
	import { Tabs as TabsPrimitive } from 'bits-ui';
	import { sortRooms } from '#lib/instances/room-order.js';
	import PlatformBadge from '#lib/components/common/platform-badge.svelte';
	import Eye from '@lucide/svelte/icons/eye';
	import Flag from '@lucide/svelte/icons/flag';
	import InstanceActions from '#lib/components/instance/instance-actions.svelte';
	import InstanceInfo from '#lib/components/instance/instance-info.svelte';
	import MessageSquare from '@lucide/svelte/icons/message-square';
	import { canOpenInGame, instanceDialogs, closedInstances, instanceCreator } from '#lib/instances/instance-launch.svelte.js';
	import Globe2 from '@lucide/svelte/icons/globe';
	import Home from '@lucide/svelte/icons/house';
	import ImageIcon from '@lucide/svelte/icons/image';
	import LineChart from '@lucide/svelte/icons/chart-line';
	import LockKeyhole from '@lucide/svelte/icons/lock-keyhole';
	import MoreHorizontal from '@lucide/svelte/icons/ellipsis';
	import Pencil from '@lucide/svelte/icons/pencil';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import WorldRating from '#lib/components/details/world-rating.svelte';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import Upload from '@lucide/svelte/icons/upload';
	import Wand2 from '@lucide/svelte/icons/wand-sparkles';
	import ActionDialogs from '#lib/components/dialogs/action-dialogs.svelte';
	import CopyIdRow from '#lib/components/details/copy-id-row.svelte';
	import InfoRow from '#lib/components/details/info-row.svelte';
	import JsonCard from '#lib/components/details/json-card.svelte';
	import MemoCard from '#lib/components/details/memo-card.svelte';
	import SectionCard from '#lib/components/details/section-card.svelte';
	import ShareMenu from '#lib/components/details/share-menu.svelte';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { appearance, sortInstanceUsers } from '#lib/settings/appearance.svelte.js';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { accountPath } from '#lib/api/client.js';
	import { commaNumber, formatDate, timeAgo, timeToText } from '#lib/helpers/format.js';
	import { userHref, vrchatUrl } from '#lib/api/links.js';
	import type { Friend } from '#lib/api/types.js';
	import ChevronDown from '@lucide/svelte/icons/chevron-down';
	import { sdkUnityVersion } from '#lib/content/sdk-unity-version.svelte.js';
	import { authorTagsText, availablePlatforms, contentLabel, contentTagsOf, NONE, openPackage, platformCreatedAt, platformText, TAB_CONTENT, TAB_LIST, TAB_LIST_WRAP, TAB_TRIGGER, INFO_ROW, SECTION, CARD, PANEL, HEADER_CARD, RAIL, TITLE_BUTTON } from '#lib/details.js';
	import ContentImageUpload from '#lib/components/details/content-image-upload.svelte';
	import SetWorldTagsDialog from '#lib/components/details/set-world-tags-dialog.svelte';
	import WorldAllowedDomainsDialog from '#lib/components/details/world-allowed-domains-dialog.svelte';
	import WorldStoreTab from '#lib/components/details/world-store-tab.svelte';
	import Download from '@lucide/svelte/icons/download';
	import { parseLocation } from '#lib/instances/location.js';
	import PersonRow from '#lib/components/details/person-row.svelte';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's world dialog (WorldDialog.vue and its parts), class for class: a summary rail
	// with the image on top, and the instances beside it.
	let { worldId, location, shortName }: { worldId: string; location?: string; shortName?: string } = $props();



	type Room = { location: string; occupants: number; friends: Friend[]; shortName?: string };

	const owner = $derived(vrchatAuth.ownerUserId);
	const details = new WorldDetails(() => owner);
	const actions = details.actions;
	const world = $derived(details.world);
	const stats = $derived(details.stats);
	const friends = $derived(details.friends);
	const hasPersistData = $derived(details.hasPersistData);
	const loadError = $derived(details.loadError);
	const fileAnalysis = $derived(details.fileAnalysis);
	const base = $derived(details.base);
	const isAuthor = $derived(details.isAuthor);
	const isHome = $derived(details.isHome);
	let refreshing = $state(false);
	let previousOpen = $state(false);
	let historyLocation = $state<string>();
	let imageError = $state(false);
	let activeTab = $state('instances');
	let tagsOpen = $state(false);
	let domainsOpen = $state(false);
	let imageUpload = $state<ContentImageUpload | undefined>();
	// The original's Timer beside each friend in an instance: time there, every 15 seconds.
	const now = $derived(clock(15_000).now);

	const tags = $derived(world?.tags ?? []);
	const isLabs = $derived(tags.includes('system_labs'));
	const isPublished = $derived(tags.includes('system_approved') || isLabs);
	const platforms = $derived(availablePlatforms(world?.unityPackages));
	const authorTags = $derived(authorTagsText(tags));
	const contentTags = $derived(contentTagsOf(tags));
	// The original's worldDialogPlatform: packages the SDK's Unity can open, variants included.
	const platformLines = $derived(platformText(world?.unityPackages, { sdkUnityVersion: sdkUnityVersion(owner), skipVariants: false }));
	const platformDates = $derived(platformCreatedAt(world?.unityPackages));
	const favoriteRate = $derived(world?.favorites && world.visits ? Math.round((world.favorites / world.visits) * 10000) / 100 : undefined);

	// VRChat's open instances, plus any instance a friend is in that it didn't list.
	const rooms = $derived.by((): Room[] => {
		const byLocation = new Map<string, Room>();
		for (const [instance, occupants] of world?.instances ?? []) {
			const location = `${worldId}:${instance}`;
			byLocation.set(location, { location, occupants, friends: [] });
		}
		const listed = new Set(byLocation.keys());
		for (const friend of friends) {
			if (!friend.location?.startsWith(`${worldId}:`)) continue;
			const room = byLocation.get(friend.location) ?? { location: friend.location, occupants: 0, friends: [] };
			room.friends.push(friend);
			byLocation.set(friend.location, room);
		}
		// The instance this was opened from comes first, even when VRChat does not list it.
		// As in the original, it carries the short name it was opened with only when VRChat did not list it.
		if (location && !listed.has(location)) byLocation.set(location, { ...(byLocation.get(location) ?? { location, occupants: 0, friends: [] }), shortName });
		// The original's room order: the instance this was opened from, then the game's own instance, then
		// by friends there (by players when neither has friends), and the instance id to keep it stable (upstream PR 1419).
		// The original's isRoomVisible: age-gated and closed instances follow their Display settings.
		const visible = (room: Room) => {
			if (!appearance.isAgeGatedInstancesVisible.value && room.location.includes('~ageGate')) return false;
			if (!appearance.isClosedInstancesVisible.value && closedInstances.get(room.location)) return false;
			return true;
		};
		for (const room of byLocation.values()) room.friends = sortInstanceUsers(room.friends);
		return sortRooms([...byLocation.values()].filter(visible), location, sidebarData.currentLocation);
	});

	// A read that failed is said, not shown as nothing there.
	const failedParts = $derived.by((): [string, string][] => {
		const notes: Record<string, (error: string) => string> = {
			live: (error) => m.dialog_world_live_failed({ error }),
			stats: (error) => m.dialog_world_stats_failed({ error }),
			friends: (error) => m.dialog_world_friends_failed({ error }),
			home: (error) => m.dialog_world_home_failed({ error }),
			persist: (error) => m.dialog_world_persist_failed({ error }),
			files: (error) => m.dialog_world_files_failed({ error })
		};
		return Object.entries(notes)
			.filter(([part]) => details.parts[part as keyof typeof details.parts] === 'failed')
			.map(([part, note]) => [part, note(details.errors[part as keyof typeof details.errors] ?? '')]);
	});

	const hasDate = (value: string | undefined) => !!value && value !== 'none';

	// The original's world cache row: VRChat's cached bundle on the PC.
	const bundle = new BundleCache();
	$effect(() => {
		const ref = world;
		const sdk = sdkUnityVersion(owner);
		bundle.refresh(ref, sdk);
	});

	async function refresh() {
		refreshing = true;
		await details.load(worldId);
		refreshing = false;
	}

	openItem(
		() => owner,
		() => worldId,
		(id) => {
			historyLocation = undefined;
			details.open(id);
			activeTab = 'instances';
			imageError = false;
		}
	);

	$effect(() => onItemChanged('world', () => worldId, () => details.load(worldId)));
</script>

{#if !world}
	<LoadFallback error={loadError} id={worldId} {refreshing} label={m.dialog_world_actions_refresh()} onrefresh={refresh} />
{:else}
	<div class="flex min-h-0 min-w-0 flex-1 flex-row" data-slot="world-details">
		<div class={RAIL}>
			<div class={HEADER_CARD}>
				<div class="relative aspect-4/3">
					{#if world.thumbnailImageUrl && !imageError}
						<ViewableImage src={world.thumbnailImageUrl} full={world.imageUrl} class="absolute inset-0" imageClass="size-full object-cover" onerror={() => (imageError = true)} />
					{:else}
						<div class="absolute inset-0 flex items-center justify-center bg-muted"><ImageIcon class="size-8 text-muted-foreground" /></div>
					{/if}
				</div>
				<div class="flex flex-col p-3">
					<div class="flex justify-between gap-2">
						<div class="min-w-0 flex-1">
							<button type="button" class={TITLE_BUTTON} title={world.name || worldId} onclick={() => details.copyName()}>
								{#if isHome}<Home class="mr-1 inline-block size-4" />{/if}{world.name || worldId}
							</button>
							{#if world.authorId}
								<a class="flex max-w-30 cursor-pointer flex-wrap font-mono text-xs text-muted-foreground" href={userHref(world.authorId)}>{world.authorName || world.authorId}</a>
							{/if}
						</div>
						{#if bundle.inCache}
							<Button variant="outline" size="icon" class="flex-none self-start rounded-lg" title={m.dialog_world_actions_delete_cache_tooltip()} aria-label={m.dialog_world_actions_delete_cache_tooltip()} disabled={desktop.gameRunning && bundle.locked} onclick={() => bundle.delete(world, sdkUnityVersion(owner))}><Trash2 /></Button>
						{/if}
						<FavoriteButton type="world" targetId={worldId} class="flex-none self-start" />
						<DropdownMenu.Root>
							<DropdownMenu.Trigger>
								{#snippet child({ props })}
									<Button {...props} variant="outline" size="icon" class="flex-none self-start rounded-lg" aria-label={m.nav_tooltip_manage()}><MoreHorizontal /></Button>
								{/snippet}
							</DropdownMenu.Trigger>
							<DropdownMenu.Content class="w-auto whitespace-nowrap">
								<DropdownMenu.Item disabled={refreshing} onSelect={refresh}><RefreshCw class="size-4" /> {m.dialog_world_actions_refresh()}</DropdownMenu.Item>
								<ShareMenu kind="world" url={vrchatUrl('world', worldId)} name={world.name} id={worldId} {actions} />
								<DropdownMenu.Separator />
								<DropdownMenu.Item onSelect={() => (instanceDialogs.newInstance = { worldId })}><Flag class="size-4" /> {m.dialog_world_actions_new_instance()}</DropdownMenu.Item>
								<DropdownMenu.Item onSelect={() => details.newInstanceAndInvite()}><MessageSquare class="size-4" /> {canOpenInGame() ? m.dialog_world_actions_new_instance_and_open_ingame() : m.dialog_world_actions_new_instance_and_self_invite()}</DropdownMenu.Item>
								<DropdownMenu.Item onSelect={() => (previousOpen = true)}><LineChart class="size-4" /> {m.dialog_world_actions_show_previous_instances()}</DropdownMenu.Item>
								<DropdownMenu.Separator />
								{#if isHome}
									<DropdownMenu.Item onSelect={() => details.resetHome()}><Wand2 class="size-4" /> {m.dialog_world_actions_reset_home()}</DropdownMenu.Item>
								{:else}
									<DropdownMenu.Item onSelect={() => details.makeHome()}><Home class="size-4" /> {m.dialog_world_actions_make_home()}</DropdownMenu.Item>
								{/if}
								{#if !isAuthor}
									<DropdownMenu.Item disabled={!hasPersistData} onSelect={() => details.deletePersistentData()}><Upload class="size-4" /> {m.dialog_world_actions_delete_persistent_data()}</DropdownMenu.Item>
								{:else}
									<DropdownMenu.Item onSelect={() => details.rename()}><Pencil class="size-4" /> {m.dialog_world_actions_rename()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => details.changeDescription()}><Pencil class="size-4" /> {m.dialog_world_actions_change_description()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => details.changeCapacity()}><Pencil class="size-4" /> {m.dialog_world_actions_change_capacity()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => details.changeRecommendedCapacity()}><Pencil class="size-4" /> {m.dialog_world_actions_change_recommended_capacity()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => details.changePreview()}><Pencil class="size-4" /> {m.dialog_world_actions_change_preview()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => (tagsOpen = true)}><Pencil class="size-4" /> {m.dialog_world_actions_change_warnings_settings_tags()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => (domainsOpen = true)}><Pencil class="size-4" /> {m.dialog_world_actions_change_allowed_video_player_domains()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => imageUpload?.pick()}><ImageIcon class="size-4" /> {m.dialog_world_actions_change_image()}</DropdownMenu.Item>
									{#if world.unityPackageUrl}
										<DropdownMenu.Item onSelect={() => openPackage(world?.unityPackageUrl)}><Download class="size-4" /> {m.dialog_world_actions_download_package()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Separator />
									{#if isPublished}
										<DropdownMenu.Item onSelect={() => details.unpublish()}><Eye class="size-4" /> {m.dialog_world_actions_unpublish()}</DropdownMenu.Item>
									{:else}
										<DropdownMenu.Item onSelect={() => details.publish()}><Eye class="size-4" /> {m.dialog_world_actions_publish_to_labs()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Item disabled={!hasPersistData} onSelect={() => details.deletePersistentData()}><Upload class="size-4" /> {m.dialog_world_actions_delete_persistent_data()}</DropdownMenu.Item>
									<DropdownMenu.Item variant="destructive" onSelect={() => details.remove()}><Trash2 class="size-4" /> {m.dialog_world_actions_delete()}</DropdownMenu.Item>
								{/if}
							</DropdownMenu.Content>
						</DropdownMenu.Root>
					</div>

					<div class="mt-2 flex flex-wrap items-center gap-1">
						<Badge variant="outline">{isLabs ? m.dialog_world_tags_labs() : world.releaseStatus === 'public' ? m.dialog_world_tags_public() : m.dialog_world_tags_private()}</Badge>
						{#if platforms.has('standalonewindows')}
							<PlatformBadge platform="standalonewindows" notes={[fileAnalysis.standalonewindows?._fileSize]} />
						{/if}
						{#if platforms.has('android')}
							<PlatformBadge platform="android" notes={[fileAnalysis.android?._fileSize]} />
						{/if}
						{#if platforms.has('ios')}
							<PlatformBadge platform="ios" notes={[fileAnalysis.ios?._fileSize]} />
						{/if}
						{#if tags.includes('feature_avatar_scaling_disabled')}<Badge variant="outline">{m.dialog_world_tags_avatar_scaling_disabled()}</Badge>{/if}
						{#if tags.includes('feature_focus_view_disabled')}<Badge variant="outline">{m.dialog_world_tags_focus_view_disabled()}</Badge>{/if}
						{#if world.unityPackageUrl}<Badge variant="outline">{m.dialog_world_tags_future_proofing()}</Badge>{/if}
						{#if bundle.inCache}<Badge variant="outline" class="cursor-pointer" onclick={() => bundle.open()}>{bundle.size} | {m.dialog_world_tags_cache()}</Badge>{/if}
					</div>
					{#if contentTags.length}
						<div class="mt-1 flex flex-wrap gap-1">
							{#each contentTags as tag (tag)}
								<Badge variant="outline">{contentLabel(tag)}</Badge>
							{/each}
						</div>
					{/if}
					{#if actions.error}
						<p class="mt-2 text-xs text-destructive">{actions.error}</p>
					{/if}
					{#each failedParts as [part, text] (part)}
						<p class="mt-2 text-xs text-destructive">{text}</p>
					{/each}
				</div>
			</div>

			<div class="mt-2.5 flex flex-col gap-2.5">
				<SectionCard title={m.dialog_user_info_vrcx_info()}>
					<div class="flex flex-col gap-1.5">
						<InfoRow label={m.dialog_world_info_last_visited()} value={timeAgo(stats?.lastVisit)} title={formatDate(stats?.lastVisit)} truncate />
						<button type="button" class="{INFO_ROW} cursor-pointer text-left" title={m.dialog_user_info_open_previous_instance()} onclick={() => (previousOpen = true)}>
							<span class="shrink-0 text-muted-foreground">{m.dialog_world_info_visit_count()}</span>
							<span class="text-right text-muted-foreground">{stats?.visitCount ? String(stats.visitCount) : NONE}</span>
						</button>
						<InfoRow label={m.dialog_world_info_time_spent()} value={stats?.timeSpentMs ? timeToText(stats.timeSpentMs) : NONE} truncate />
					</div>
				</SectionCard>
				<SectionCard title={m.dialog_world_info_header()}>
					<div class="flex flex-col gap-1.5">
						{#if world.previewYoutubeId}
							<a class={INFO_ROW} href={`https://www.youtube.com/watch?v=${world.previewYoutubeId}`} target="_blank" rel="noreferrer" onclick={(event) => { event.preventDefault(); openExternalLink(event.currentTarget.href); }}>
								<span class="shrink-0 text-muted-foreground">{m.dialog_world_info_youtube_preview()}</span>
								<span class="truncate text-right text-muted-foreground">{world.previewYoutubeId}</span>
							</a>
						{/if}
						<InfoRow label={m.dialog_world_info_created()} value={timeAgo(world.created_at)} title={formatDate(world.created_at)} truncate />
						<div class={INFO_ROW}>
							<span class="inline-flex shrink-0 items-center text-muted-foreground">
								{m.dialog_world_info_last_updated()}
								{#if Object.keys(fileAnalysis).length}
									<!-- The original's worldDialogPlatformCreatedAt: each platform's newest build. -->
									<Tooltip.Root>
										<Tooltip.Trigger><ChevronDown class="size-3" /></Tooltip.Trigger>
										<Tooltip.Content side="right">
											{#each Object.entries(platformDates ?? {}) as [platform, createdAt] (platform)}
												<div class="flex w-full justify-between">
													<span class="mr-1">{platform}:</span>
													<span>{formatDate(createdAt)}</span>
												</div>
											{/each}
										</Tooltip.Content>
									</Tooltip.Root>
								{/if}
							</span>
							<span class="truncate text-right text-muted-foreground" title={formatDate(world.updated_at)}>{timeAgo(world.updated_at)}</span>
						</div>
						<InfoRow label={m.dialog_world_info_capacity()} value={`${commaNumber(world.recommendedCapacity)} (${commaNumber(world.capacity)})`} truncate />
						<InfoRow label={m.dialog_world_info_author_tags()} value={authorTags || NONE} title={authorTags} truncate />
						<InfoRow label={m.dialog_world_info_visits()} value={commaNumber(world.visits)} truncate />
						<InfoRow label={m.dialog_world_info_favorites()} value={`${commaNumber(world.favorites)}${favoriteRate !== undefined ? ` (${favoriteRate}%)` : ''}`} truncate />
						{#if hasDate(world.labsPublicationDate)}
							<InfoRow label={m.dialog_world_info_labs_publication_date()} value={timeAgo(world.labsPublicationDate)} title={formatDate(world.labsPublicationDate)} truncate />
						{/if}
						{#if hasDate(world.publicationDate)}
							<InfoRow
								label={m.dialog_world_info_publication_date()}
								value={timeAgo(world.publicationDate)}
								title={hasDate(world.labsPublicationDate) ? `${formatDate(world.publicationDate)}\n${m.dialog_world_info_time_in_labs()} ${timeToText(new Date(world.publicationDate!).getTime() - new Date(world.labsPublicationDate!).getTime())}` : formatDate(world.publicationDate)}
								truncate
							/>
						{/if}
						<InfoRow label={m.dialog_world_info_heat()} value={commaNumber(world.heat)} truncate />
						<InfoRow label={m.dialog_world_info_popularity()} value={commaNumber(world.popularity)} truncate />
						<InfoRow label={m.dialog_world_info_version()} value={String(world.version ?? NONE)} truncate />
						<InfoRow label={m.dialog_world_info_platform()} value={platformLines ? platformLines.split('\n')[0] : NONE} title={platformLines} truncate />
						<CopyIdRow label={m.dialog_world_info_id()} oncopy={() => details.copyId()} />
					</div>
				</SectionCard>
			</div>
		</div>

		<div class="flex min-h-0 min-w-0 flex-1 flex-col">
			<TabsPrimitive.Root bind:value={activeTab} class="flex min-h-0 w-full min-w-0 flex-1 flex-col">
				<div class={TAB_LIST_WRAP}>
					<TabsPrimitive.List class={TAB_LIST}>
						<TabsPrimitive.Trigger value="instances" class={TAB_TRIGGER}>{m.dialog_world_instances_header()}</TabsPrimitive.Trigger>
						{#if world.storeId}<TabsPrimitive.Trigger value="store" class={TAB_TRIGGER}>{m.dialog_world_store_header()}</TabsPrimitive.Trigger>{/if}
						<TabsPrimitive.Trigger value="json" class={TAB_TRIGGER}>{m.dialog_world_json_header()}</TabsPrimitive.Trigger>
					</TabsPrimitive.List>
					{#if owner}<WorldRating path={base} />{/if}
				</div>

				<TabsPrimitive.Content value="instances" class={TAB_CONTENT}>
					<div class="my-2 {PANEL}">
						<div class="mb-2 flex items-start justify-between border-b border-border pb-2">
							<div class={SECTION}>{m.dialog_world_instances_header()}</div>
							<div class="flex items-center gap-1 text-[12px] text-muted-foreground">
								<span class="inline-flex items-center gap-1 leading-none"><Globe2 class="size-3" /> {m.dialog_world_instances_public_count({ count: world.publicOccupants ?? 0 })}</span>
								<span class="ml-2 inline-flex items-center gap-1 leading-none"><LockKeyhole class="size-3" /> {m.dialog_world_instances_private_count({ count: world.privateOccupants ?? 0 })}</span>
							</div>
						</div>
						<!-- The original's instance rows (upstream c81158dc): the name with its creator or group on the
						     left, the info and then the buttons on the right, and the friends there in a grid under
						     it. The info is drawn before the buttons whichever the markup's order (-order-1). -->
						<div class="flex flex-col">
							{#each rooms as room (room.location)}
								{@const L = parseLocation(room.location)}
								{@const creatorId = instanceCreator(room.location, L.userId)}
								<div class="py-1 first:pt-0 last:pb-0">
									<div class="flex items-center gap-2 text-sm">
										<div class="-order-2 flex min-w-0 flex-1 items-center gap-2">
											<InstanceCategory location={room.location} />
											<InstanceName location={room.location} shortName={room.shortName} worldDialogShortName={shortName} currentUserId={vrchatAuth.ownerUserId} bold={room.location === location} />
											{#if creatorId}
												<InstanceCreator userId={creatorId} />
											{:else if L.groupId}
												<InstanceGroup groupId={L.groupId} />
											{/if}
										</div>
										<InstanceActions location={room.location} shortName={room.shortName} friendIds={new Set(friends.map((f) => f.userId))} />
										<InstanceInfo class="-order-1 shrink-0 flex-row-reverse" location={room.location} friendCount={room.friends.length} listedOccupants={room.occupants} showRefresh onhistory={(at) => (historyLocation = at)} />
									</div>
									{#if room.friends.length}
										<InstanceUserList class="mt-0.5">
											{#each room.friends as friend (friend.userId)}
												<PersonRow fill userId={friend.userId} name={friend.displayName} image={friend.thumbnailImageUrl} {friend} detail={friend.locationSince ? undefined : NONE} timed creator={isInstanceCreator(friend.userId, creatorId)} />
											{/each}
										</InstanceUserList>
									{/if}
								</div>
							{:else}
								<p class="text-xs text-muted-foreground">{NONE}</p>
							{/each}
						</div>
					</div>
					{#if world.description && world.name !== world.description}
						<div class={CARD}>
							<div class="flex justify-between border-b border-border pb-2"><div class={SECTION}>{m.dialog_world_info_description()}</div></div>
							<div class="flex items-start"><span class="min-w-0 flex-1 py-2 wrap-anywhere whitespace-pre-wrap">{world.description}</span></div>
						</div>
					{/if}
					<MemoCard path={`/1/worlds/${encodeURIComponent(worldId)}/memo`} />
				</TabsPrimitive.Content>

				{#if world.storeId}
					<TabsPrimitive.Content value="store" class={TAB_CONTENT}>
						<WorldStoreTab path={base} storeId={world.storeId} accountPath={accountPath(owner)} buyerId={owner} />
					</TabsPrimitive.Content>
				{/if}

				<TabsPrimitive.Content value="json" class={TAB_CONTENT}>
					<JsonCard value={world} fileName={worldId} extra={fileAnalysis} onrefresh={refresh} />
				</TabsPrimitive.Content>
			</TabsPrimitive.Root>
		</div>
	</div>

	{#if isAuthor}
		<SetWorldTagsDialog bind:open={tagsOpen} path={base} oldTags={world.tags ?? []} oldDisabledPropAbilities={world.disabledPropAbilities ?? []} oldAiDisclosure={world.aiDisclosure ?? ''} onsaved={refresh} />
		<WorldAllowedDomainsDialog bind:open={domainsOpen} path={base} urlList={world.urlList ?? []} onsaved={refresh} />
		<ContentImageUpload bind:this={imageUpload} path={base} imageUrl={world.imageUrl ?? ''} title={m.dialog_change_content_image_world()} onuploaded={refresh} />
	{/if}
	<PreviousInstanceInfo bind:location={historyLocation} worldName={world?.name} />
	<PreviousInstancesDialog bind:open={previousOpen} kind="world" id={worldId} name={world?.name} />
	<ActionDialogs bind:confirming={actions.confirming} bind:prompting={actions.prompting} busy={actions.busy} />

{/if}
