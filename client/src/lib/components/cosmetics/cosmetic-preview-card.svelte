<script lang="ts">
	import IconFrame from './icon-frame.svelte';
	import NameplateEffect from './nameplate-effect.svelte';
	import ProfileEffect from './profile-effect.svelte';
	import { imageSrc } from '#lib/api/links.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { cosmeticOfKind } from '#lib/content/inventory.js';
	import { ownProfile } from '#lib/content/own-profile.svelte.js';
	import { userImage } from '#lib/people/user-display.js';
	import type { Cosmetic } from '#lib/settings/cosmetics.svelte.js';

	// The original's CosmeticPreviewCard (upstream 71e5dce7): the user's own profile card wearing the
	// icon frame, profile effect and nameplate effect an inventory item or store listing gives, shown
	// whatever the Profile Cosmetics setting says. The banner is chosen as the user pop-up chooses it.
	let { items }: { items: Cosmetic[] } = $props();

	$effect(() => ownProfile.load(vrchatAuth.ownerUserId));
	const me = $derived(ownProfile.value);
	const iconFrame = $derived(cosmeticOfKind(items, 'iconFrame'));
	const profileEffect = $derived(cosmeticOfKind(items, 'profileEffect'));
	const nameplateEffect = $derived(cosmeticOfKind(items, 'nameplateEffect'));
	const banner = $derived(me?.profilePicOverride || me?.currentAvatarImageUrl || me?.currentAvatarThumbnailImageUrl || '');
	const icon = $derived(userImage(me));
</script>

<div class="relative flex w-77 flex-col overflow-hidden rounded-t-[15px] rounded-b-lg bg-(--profile-card)" data-testid="cosmetic-preview">
	{#if profileEffect}<ProfileEffect cosmetic={profileEffect} enabled class="z-1" />{/if}
	<div class="relative aspect-17/6">
		{#if banner}
			<img class="absolute inset-0 block size-full object-cover" src={imageSrc(banner)} alt="" />
		{:else}
			<div class="absolute inset-0 bg-muted"></div>
		{/if}
		<div class="absolute bottom-0 left-3 z-20 size-24 translate-y-1/2">
			<div class="size-full overflow-hidden rounded-full bg-accent" style="filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.95)) drop-shadow(0 0 4px rgb(0 0 0 / 0.75)) drop-shadow(0 2px 8px rgb(0 0 0 / 0.55));">
				{#if icon}<img class="size-full object-cover" src={imageSrc(icon)} alt="" />{/if}
			</div>
			{#if iconFrame}<IconFrame cosmetic={iconFrame} enabled class="z-2" />{/if}
		</div>
	</div>
	{#if nameplateEffect}<NameplateEffect cosmetic={nameplateEffect} enabled />{/if}
	<div class="relative z-40 flex flex-col gap-1 px-3 pt-15 pb-3">
		<span class="truncate font-bold">{me?.displayName ?? ''}</span>
		{#if me?.pronouns}<span class="truncate text-xs text-muted-foreground">{me.pronouns}</span>{/if}
		{#if me?.statusDescription}<span class="truncate text-xs">{me.statusDescription}</span>{/if}
	</div>
</div>
