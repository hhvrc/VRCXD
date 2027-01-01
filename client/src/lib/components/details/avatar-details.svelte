<script lang="ts">
	import { untrack } from 'svelte';
	import LoadFallback from '#lib/components/details/load-fallback.svelte';
	import { openItem } from '#lib/helpers/open-item.svelte.js';
	import { m } from '#lib/paraglide/messages.js';
	import { AvatarDetails } from '#lib/avatars/avatar-details.svelte.js';
	import { parseAvatarId, safeAvatar } from '#lib/avatars/safe-avatar.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';
	import { onItemChanged } from '#lib/api/live.svelte.js';
	import FavoriteButton from '#lib/components/favorites/favorite-button.svelte';
	import { Tabs as TabsPrimitive } from 'bits-ui';
	import PlatformBadge, { type Platform } from '#lib/components/common/platform-badge.svelte';
	import Check from '@lucide/svelte/icons/check';
	import CheckCircle from '@lucide/svelte/icons/circle-check';
	import ImageIcon from '@lucide/svelte/icons/image';
	import MoreHorizontal from '@lucide/svelte/icons/ellipsis';
	import Pencil from '@lucide/svelte/icons/pencil';
	import Shield from '@lucide/svelte/icons/shield';
	import ShieldOff from '@lucide/svelte/icons/shield-off';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import UserIcon from '@lucide/svelte/icons/user';
	import XCircle from '@lucide/svelte/icons/circle-x';
	import ActionDialogs from '#lib/components/dialogs/action-dialogs.svelte';
	import AvatarGallery from '#lib/components/details/avatar-gallery.svelte';
	import AvatarListings from '#lib/components/details/avatar-listings.svelte';
	import AvatarPerformance from '#lib/components/details/avatar-performance.svelte';
	import ContentImageUpload from '#lib/components/details/content-image-upload.svelte';
	import SetAvatarStylesDialog from '#lib/components/details/set-avatar-styles-dialog.svelte';
	import { goto } from '$app/navigation';
	import { showSetAvatarTagsDialog } from '#lib/content/set-avatar-tags.svelte.js';
	import Download from '@lucide/svelte/icons/download';
	import CopyIdRow from '#lib/components/details/copy-id-row.svelte';
	import InfoRow from '#lib/components/details/info-row.svelte';
	import JsonCard from '#lib/components/details/json-card.svelte';
	import MemoCard from '#lib/components/details/memo-card.svelte';
	import SectionCard from '#lib/components/details/section-card.svelte';
	import ShareMenu from '#lib/components/details/share-menu.svelte';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import { accountPath } from '#lib/api/client.js';
	import { formatDate, timeAgo, timeToText } from '#lib/helpers/format.js';
	import { userHref, vrchatUrl } from '#lib/api/links.js';
	import { sdkUnityVersion } from '#lib/content/sdk-unity-version.svelte.js';
	import { BundleCache } from '#lib/agent/bundle-cache.svelte.js';
	import { desktop } from '#lib/agent/desktop.svelte.js';
	import { authorTagsText, contentLabel, contentTagsOf, NONE, openPackage, platformPackage, platformText, SECTION, TAB_CONTENT, TAB_LIST, TAB_LIST_WRAP, TAB_TRIGGER, CARD, HEADER_CARD, RAIL, TITLE_BUTTON } from '#lib/details.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's avatar dialog (AvatarDialog.vue), class for class.
	let { avatarId }: { avatarId: string } = $props();

	const RATINGS: Record<string, string> = { VeryPoor: 'Very Poor' };

	const owner = $derived(vrchatAuth.ownerUserId);
	const details = new AvatarDetails(() => owner);
	const actions = details.actions;
	const avatar = $derived(details.avatar);
	const isBlocked = $derived(details.isBlocked);
	const isCurrent = $derived(details.isCurrent);
	const timeSpentMs = $derived(details.timeSpentMs);
	const loadError = $derived(details.loadError);
	const fileAnalysis = $derived(details.fileAnalysis);
	const base = $derived(details.base);
	const isOwner = $derived(details.isOwner);
	// The server takes only a VRChat avatar id, so an old one (b_...) is not offered as safe.
	const canBeSafe = $derived(!!parseAvatarId(avatarId));
	const safeAvatarId = $derived(accountSettings.settings?.safeAvatarId ?? null);
	const isSafe = $derived(canBeSafe && safeAvatarId === parseAvatarId(avatarId));
	let refreshing = $state(false);
	let imageError = $state(false);
	let activeTab = $state('info');
	let stylesOpen = $state(false);
	let imageUpload = $state<ContentImageUpload | undefined>();
	const tags = $derived(avatar?.tags ?? []);
	const packages = $derived(avatar?.unityPackages ?? []);
	const contentTags = $derived(contentTagsOf(tags));
	const authorTags = $derived(authorTagsText(tags));
	const isQuestFallback = $derived(tags.some((t) => t.includes('quest')));
	const impostor = $derived(details.impostor);
	// The original's avatarDialogPlatform: no impostors, and only packages the SDK's Unity can open.
	const platformLines = $derived(platformText(packages, { sdkUnityVersion: sdkUnityVersion(owner) }));

	function ratingFor(platform: string): string | undefined {
		const stored = platform === 'standalonewindows' ? avatar?.performance?.standalonewindows : platform === 'android' ? avatar?.performance?.android : avatar?.performance?.ios;
		const rating = platformPackage(packages, platform)?.performanceRating || stored;
		return rating ? (RATINGS[rating] ?? rating) : undefined;
	}

	// The original's fileAnalysis: each platform's bundle size, shown on its badge.
	// The Performance tab is there once VRChat's analysis of some bundle has the avatar's stats.
	const hasStats = $derived(Object.values(fileAnalysis).some((analysis) => !!analysis.avatarStats));

	// The original's avatar cache row: VRChat's cached bundle on the PC.
	const bundle = new BundleCache();
	$effect(() => {
		const ref = avatar;
		const sdk = sdkUnityVersion(owner);
		bundle.refresh(ref, sdk);
	});

	async function refresh() {
		refreshing = true;
		await details.load(avatarId);
		refreshing = false;
	}

	openItem(
		() => owner,
		() => avatarId,
		(id) => {
			activeTab = 'info';
			imageError = false;
			details.open(id);
		}
	);




	// The account's settings, kept by this server, say whether this is its safe avatar.
	$effect(() => {
		if (owner && canBeSafe) untrack(() => void safeAvatar.loadBadge());
	});

	$effect(() => onItemChanged('avatar', () => avatarId, () => details.load(avatarId)));
</script>

{#snippet platformBadge(platform: Platform)}
	{#if details.platforms.has(platform)}
		<PlatformBadge {platform} class="mt-1.5 mr-1.5" notes={[ratingFor(platform), fileAnalysis[platform]?._fileSize]} />
	{/if}
{/snippet}

{#if !avatar}
	<LoadFallback error={loadError} id={avatarId} {refreshing} label={m.dialog_avatar_actions_refresh()} onrefresh={refresh} />
{:else}
	<div class="flex min-h-0 min-w-0 flex-1 flex-row" data-slot="avatar-details">
		<div class={RAIL}>
			<div class={HEADER_CARD}>
				<div class="relative aspect-4/3">
					{#if avatar.thumbnailImageUrl && !imageError}
						<ViewableImage src={avatar.thumbnailImageUrl} full={avatar.imageUrl} class="absolute inset-0" imageClass="size-full object-cover" onerror={() => (imageError = true)} />
					{:else}
						<div class="absolute inset-0 flex items-center justify-center bg-muted"><ImageIcon class="size-8 text-muted-foreground" /></div>
					{/if}
				</div>
				<div class="grid grid-cols-[minmax(0,1fr)_auto] gap-x-2 p-3">
					<div class="col-start-1 row-start-1 overflow-hidden">
						<button type="button" class={TITLE_BUTTON} title={avatar.name || avatarId} onclick={() => actions.copy(avatar?.name ?? '')}>{avatar.name || avatarId}</button>
					</div>
					<div class="col-start-1 row-start-2 flex flex-col gap-1">
						{#if avatar.authorId}
							<a class="flex max-w-30 cursor-pointer flex-wrap font-mono text-xs text-muted-foreground" href={userHref(avatar.authorId)}>{avatar.authorName || avatar.authorId}</a>
						{/if}
					</div>
					<div class="col-span-2 flex flex-wrap items-center">
						<Badge variant="outline" class="mt-1.5 mr-1.5">{avatar.releaseStatus === 'public' ? 'Public' : 'Private'}</Badge>
						{#if isSafe}<Badge variant="outline" class="mt-1.5 mr-1.5" title={m.safe_avatar_description()}><Shield /> {m.safe_avatar_header()}</Badge>{/if}
						{@render platformBadge('standalonewindows')}
						{@render platformBadge('android')}
						{@render platformBadge('ios')}
						{#if bundle.inCache}<Badge variant="outline" class="mt-1.5 mr-1.5 cursor-pointer" onclick={() => bundle.open()}>{bundle.size}&nbsp;{m.dialog_avatar_tags_cache()}</Badge>{/if}
						{#if avatar.styles?.primary || avatar.styles?.secondary}
							<Badge variant="outline" class="mt-1.5 mr-1.5">
								Styles
								{#if avatar.styles.primary}<span class="ml-1.5 border-l-[0.8px] border-solid pl-1.5 text-muted-foreground">{avatar.styles.primary}</span>{/if}
								{#if avatar.styles.secondary}<span class="ml-1.5 border-l-[0.8px] border-solid pl-1.5 text-muted-foreground">{avatar.styles.secondary}</span>{/if}
							</Badge>
						{/if}
						{#if isQuestFallback}<Badge variant="outline" class="mt-1.5 mr-1.5">{m.dialog_avatar_tags_fallback()}</Badge>{/if}
						{#if impostor}
							<Badge variant="outline" class="mt-1.5 mr-1.5">
								{m.dialog_avatar_tags_impostor()}
								{#if impostor.impostorizerVersion}<span class="ml-1.5 border-l-[0.8px] border-solid pl-1.5 text-muted-foreground">v{impostor.impostorizerVersion}</span>{/if}
							</Badge>
						{/if}
						{#if avatar.unityPackageUrl}<Badge variant="outline" class="mt-1.5 mr-1.5">{m.dialog_avatar_tags_future_proofing()}</Badge>{/if}
						{#each contentTags as tag (tag)}
							<Badge variant="outline" class="mt-1.5 mr-1.5">{contentLabel(tag)}</Badge>
						{/each}
					</div>
					<div class="col-start-2 row-span-2 row-start-1 grid flex-none grid-cols-2 items-center justify-end gap-2 self-start">
						<FavoriteButton type="avatar" targetId={avatarId} />
						<DropdownMenu.Root>
							<DropdownMenu.Trigger>
								{#snippet child({ props })}
									<Button {...props} variant={isBlocked ? 'destructive' : 'outline'} size="icon" class="rounded-lg" aria-label={m.nav_tooltip_manage()}><MoreHorizontal /></Button>
								{/snippet}
							</DropdownMenu.Trigger>
							<DropdownMenu.Content class="w-auto whitespace-nowrap">
								<DropdownMenu.Item disabled={refreshing} onSelect={refresh}><RefreshCw class="size-4" /> {m.dialog_avatar_actions_refresh()}</DropdownMenu.Item>
								<ShareMenu kind="avatar" url={vrchatUrl('avatar', avatarId)} name={avatar.name} id={avatarId} {actions} />
								<DropdownMenu.Separator />
								{#if isSafe}
									<DropdownMenu.Item disabled={safeAvatar.busy} onSelect={() => safeAvatar.change(null)}><ShieldOff class="size-4" /> {m.safe_avatar_clear()}</DropdownMenu.Item>
								{:else if canBeSafe}
									<DropdownMenu.Item disabled={safeAvatar.busy} onSelect={() => safeAvatar.change(avatarId)}><Shield class="size-4" /> {safeAvatarId ? m.safe_avatar_replace() : m.safe_avatar_set()}</DropdownMenu.Item>
								{/if}
								{#if isBlocked}
									<DropdownMenu.Item onSelect={() => details.unblock()}><CheckCircle class="size-4" /> {m.dialog_avatar_actions_unblock()}</DropdownMenu.Item>
								{:else}
									<DropdownMenu.Item onSelect={() => details.block()}><XCircle class="size-4" /> {m.dialog_avatar_actions_block()}</DropdownMenu.Item>
								{/if}
								{#if isQuestFallback}
									<DropdownMenu.Item onSelect={() => details.selectFallback()}><Check class="size-4" /> {m.dialog_avatar_actions_select_fallback()}</DropdownMenu.Item>
								{/if}
								{#if isOwner}
									<DropdownMenu.Separator />
									{#if avatar.releaseStatus === 'public'}
										<DropdownMenu.Item onSelect={() => details.setReleaseStatus('private')}><UserIcon class="size-4" /> {m.dialog_avatar_actions_make_private()}</DropdownMenu.Item>
									{:else}
										<DropdownMenu.Item onSelect={() => details.setReleaseStatus('public')}><UserIcon class="size-4" /> {m.dialog_avatar_actions_make_public()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Item
										onSelect={() => details.rename()}><Pencil class="size-4" /> {m.dialog_avatar_actions_rename()}</DropdownMenu.Item
									>
									<DropdownMenu.Item
										onSelect={() => details.changeDescription()}><Pencil class="size-4" /> {m.dialog_avatar_actions_change_description()}</DropdownMenu.Item
									>
									<DropdownMenu.Item onSelect={() => avatar && showSetAvatarTagsDialog(avatar, goto)}><Pencil class="size-4" /> {m.dialog_avatar_actions_change_content_tags()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => (stylesOpen = true)}><Pencil class="size-4" /> {m.dialog_avatar_actions_change_styles_author_tags()}</DropdownMenu.Item>
									<DropdownMenu.Item onSelect={() => imageUpload?.pick()}><ImageIcon class="size-4" /> {m.dialog_avatar_actions_change_image()}</DropdownMenu.Item>
									{#if avatar.unityPackageUrl}
										<DropdownMenu.Item onSelect={() => openPackage(avatar?.unityPackageUrl)}><Download class="size-4" /> {m.dialog_avatar_actions_download_package()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Separator />
									{#if impostor}
										<DropdownMenu.Item
											onSelect={() => details.regenerateImpostor()}><RefreshCw class="size-4" /> {m.dialog_avatar_actions_regenerate_impostor()}</DropdownMenu.Item
										>
										<DropdownMenu.Item onSelect={() => details.deleteImpostor()}><Trash2 class="size-4" /> {m.dialog_avatar_actions_delete_impostor()}</DropdownMenu.Item>
									{:else}
										<DropdownMenu.Item onSelect={() => details.createImpostor()}><UserIcon class="size-4" /> {m.dialog_avatar_actions_create_impostor()}</DropdownMenu.Item>
									{/if}
									<DropdownMenu.Item
										variant="destructive"
										onSelect={() => details.remove()}><Trash2 class="size-4" /> {m.dialog_avatar_actions_delete()}</DropdownMenu.Item
									>
								{/if}
							</DropdownMenu.Content>
						</DropdownMenu.Root>
						{#if bundle.inCache}
							<Button variant="outline" size="icon" class="col-start-1 row-start-2 rounded-lg" title={m.dialog_avatar_actions_delete_cache_tooltip()} aria-label={m.dialog_avatar_actions_delete_cache_tooltip()} disabled={desktop.gameRunning && bundle.locked} onclick={() => bundle.delete(avatar, sdkUnityVersion(owner))}><Trash2 /></Button>
						{/if}
						<Button
							variant="outline"
							size="icon"
							class="rounded-lg"
							title={m.dialog_avatar_actions_select()}
							aria-label={m.dialog_avatar_actions_select()}
							disabled={isCurrent || actions.busy}
							onclick={() => details.select()}><Check /></Button
						>
					</div>
					{#if actions.error}
						<p class="col-span-2 mt-2 text-xs text-destructive">{actions.error}</p>
					{/if}
					{#if details.parts.live === 'failed'}
						<p class="col-span-2 mt-2 text-xs text-destructive">{m.dialog_avatar_live_failed({ error: details.liveError })}</p>
					{/if}
					{#if details.parts.files === 'failed'}
						<p class="col-span-2 mt-2 text-xs text-destructive">{m.dialog_avatar_files_failed({ error: details.filesError })}</p>
					{/if}
				</div>
			</div>

			<div class="mt-2.5 flex flex-col gap-2.5">
				<SectionCard title={m.dialog_avatar_info_header()}>
					<div class="flex flex-col gap-1.5">
						<InfoRow label={m.dialog_avatar_info_created_at()} value={timeAgo(avatar.created_at)} title={formatDate(avatar.created_at ?? undefined)} truncate />
						<InfoRow label={m.dialog_avatar_info_last_updated()} value={timeAgo(avatar.updated_at)} title={formatDate(avatar.updated_at ?? undefined)} truncate />
						<InfoRow label={m.dialog_avatar_info_tags()} value={authorTags || NONE} title={authorTags} truncate />
						<InfoRow label={m.dialog_avatar_info_version()} value={avatar.version ? String(avatar.version) : NONE} truncate />
						<InfoRow label={m.dialog_avatar_info_platform()} value={platformLines ? platformLines.split('\n')[0] : NONE} title={platformLines} truncate />
						<CopyIdRow label={m.dialog_avatar_info_id()} oncopy={() => actions.copy(avatarId)} />
					</div>
				</SectionCard>
				<SectionCard title={m.dialog_user_info_vrcx_info()}>
					<InfoRow label={m.dialog_avatar_info_time_spent()} value={timeSpentMs ? timeToText(timeSpentMs) : NONE} truncate />
				</SectionCard>
			</div>
		</div>

		<div class="flex min-h-0 min-w-0 flex-1 flex-col pl-4">
			<TabsPrimitive.Root bind:value={activeTab} class="flex min-h-0 w-full min-w-0 flex-1 flex-col">
				<div class={TAB_LIST_WRAP}>
					<TabsPrimitive.List class={TAB_LIST}>
						<TabsPrimitive.Trigger value="info" class={TAB_TRIGGER}>{m.dialog_avatar_info_header()}</TabsPrimitive.Trigger>
						{#if hasStats}<TabsPrimitive.Trigger value="performance" class={TAB_TRIGGER}>{m.dialog_avatar_performance_header()}</TabsPrimitive.Trigger>{/if}
						<TabsPrimitive.Trigger value="json" class={TAB_TRIGGER}>{m.dialog_avatar_json_header()}</TabsPrimitive.Trigger>
					</TabsPrimitive.List>
				</div>
				<TabsPrimitive.Content value="info" class={TAB_CONTENT}>
					{#if avatar.description && avatar.name !== avatar.description}
						<div class={CARD}>
							<div class="{SECTION} border-b border-muted-foreground/20 pb-2">{m.dialog_world_info_description()}</div>
							<div class="flex items-start"><span class="min-w-0 flex-1 py-2 wrap-anywhere whitespace-pre-wrap">{avatar.description}</span></div>
						</div>
					{/if}
					<AvatarGallery path={base} filesPath={`${accountPath(owner)}/gallery/files`} {isOwner} />
					{#if avatar.publishedListings?.length}
						<AvatarListings accountPath={accountPath(owner)} {owner} listings={avatar.publishedListings} productId={avatar.productId} />
					{/if}
					<MemoCard path={`/1/avatars/${encodeURIComponent(avatarId)}/memo`} />
				</TabsPrimitive.Content>
				{#if hasStats}
					<TabsPrimitive.Content value="performance" class={TAB_CONTENT}>
						<AvatarPerformance {fileAnalysis} />
					</TabsPrimitive.Content>
				{/if}
				<TabsPrimitive.Content value="json" class={TAB_CONTENT}>
					<JsonCard value={avatar} fileName={avatarId} extra={fileAnalysis} onrefresh={refresh} />
				</TabsPrimitive.Content>
			</TabsPrimitive.Root>
		</div>
	</div>

	<ActionDialogs bind:confirming={actions.confirming} bind:prompting={actions.prompting} busy={actions.busy} />
	{#if isOwner}
		<SetAvatarStylesDialog bind:open={stylesOpen} path={base} stylesPath={accountPath(owner, '/avatar-styles')} styles={avatar.styles} tags={avatar.tags ?? []} onsaved={refresh} />
		<ContentImageUpload bind:this={imageUpload} path={base} imageUrl={avatar.imageUrl ?? ''} title={m.dialog_change_content_image_avatar()} onuploaded={refresh} />
	{/if}

{/if}
