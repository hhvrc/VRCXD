import { parseLocation } from '#lib/instances/location.js';
import { appearance } from '#lib/settings/appearance.svelte.js';

/** Whether a location reads only "Restricted": an age-gated instance while Show Age-Gated Instances is off. */
export function hiddenByAgeGate(location: string | null | undefined): boolean {
	return !appearance.isAgeGatedInstancesVisible.value && parseLocation(location).ageGate;
}
