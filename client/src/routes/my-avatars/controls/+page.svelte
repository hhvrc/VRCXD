<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import LoginRequired from '#lib/components/layout/login-required.svelte';
	import AvatarControls from '#lib/components/avatars/avatar-controls.svelte';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The live controls of the avatar worn now. The original has no counterpart: it never read the
	// game's OSC parameters.
</script>

<svelte:head>
	<title>{m.avatar_controls_title()} · VRCXD</title>
</svelte:head>

{#if !vrchatAuth.ownerUserId}
	<LoginRequired>{m.avatar_controls_login()}</LoginRequired>
{:else}
	{#key vrchatAuth.ownerUserId}
		<AvatarControls owner={vrchatAuth.ownerUserId} />
	{/key}
{/if}
