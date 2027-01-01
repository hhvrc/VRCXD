/**
 * The six weeks a month grid shows around the date's month, each beginning with the day
 * Settings > Interface > Week Starts On names, as the original's GroupCalendarMonth does.
 */
export function monthGrid(date: Date, weekStartsOn: number): Date[] {
	const first = new Date(date.getFullYear(), date.getMonth(), 1);
	const lead = (first.getDay() - weekStartsOn + 7) % 7;
	return Array.from({ length: 42 }, (_, i) => new Date(first.getFullYear(), first.getMonth(), 1 - lead + i));
}
