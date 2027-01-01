import type { DetailEntry } from '#lib/components/charts/instance-activity-detail.svelte';

// The API returns completed stays in join order. An incomplete game log can leave
// overlapping time spans, but a minute online only counts once.
export function onlineTime(stays: DetailEntry[]): number {
	let end = -Infinity;
	let total = 0;
	for (const stay of stays) {
		const left = stay.leaveTime.getTime();
		total += Math.max(0, left - Math.max(end, stay.joinTime.getTime()));
		end = Math.max(end, left);
	}
	return total;
}

// As in the original's handleSplitActivityDetailData, returning to a location gets
// another chart. A guest who stayed through the gap belongs in both charts.
export function detailsByVisit(own: DetailEntry[], locations: DetailEntry[][], accountId: string): DetailEntry[][] {
	const guests = new Map<string, DetailEntry[]>();
	for (const group of locations) {
		if (group.length) guests.set(group[0].location, group.filter((entry) => entry.userId !== accountId));
	}
	return own.map((stay) => {
		const entries = [stay];
		for (const guest of guests.get(stay.location) ?? []) {
			if (guest.joinTime >= stay.leaveTime) break;
			if (guest.leaveTime <= stay.joinTime) continue;
			const joinTime = guest.joinTime < stay.joinTime ? stay.joinTime : guest.joinTime;
			const leaveTime = guest.leaveTime > stay.leaveTime ? stay.leaveTime : guest.leaveTime;
			entries.push({ ...guest, joinTime, leaveTime, time: leaveTime.getTime() - joinTime.getTime() });
		}
		return entries;
	});
}

// The original's InstanceActivityDetail stacks an invisible gap before each stay.
// Each player's offsets are relative to the end of their last visible bar.
export function playerBars(entries: DetailEntry[], start: number) {
	type Bar = { offset: number; time: number; entry: DetailEntry };
	const grouped = new Map<string, Bar[]>();
	const unique: DetailEntry[] = [];
	const ends = new Map<string, number>();
	for (const entry of entries) {
		const id = entry.userId;
		if (!grouped.has(id)) {
			grouped.set(id, []);
			unique.push(entry);
		}
		const previous = ends.get(id) ?? start;
		const joined = Math.max(previous, entry.joinTime.getTime());
		const left = Math.max(joined, entry.leaveTime.getTime());
		grouped.get(id)!.push({ offset: joined - previous, time: left - joined, entry });
		ends.set(id, left);
	}
	return { grouped, unique };
}
