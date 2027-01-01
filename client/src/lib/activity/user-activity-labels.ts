import { m } from '#lib/paraglide/messages.js';
import { getLocale } from '#lib/paraglide/runtime.js';
import { HOUR_LABELS } from './charts.js';

// The activity engine numbers weekdays from Sunday regardless of the display setting.
export function activityDays() {
	return [
		m.dialog_user_activity_days_sun(), m.dialog_user_activity_days_mon(), m.dialog_user_activity_days_tue(),
		m.dialog_user_activity_days_wed(), m.dialog_user_activity_days_thu(), m.dialog_user_activity_days_fri(),
		m.dialog_user_activity_days_sat()
	];
}

// Keep the axis, cell colour and tooltip on the same weekday after rotating the rows.
export function activityRows(view: { rawBuckets: number[]; normalizedBuckets: number[] }, days: string[], first: number, unit: string) {
	const dayLabels = days.slice(first).concat(days.slice(0, first));
	const slot = (hour: number, row: number) => ((row + first) % 7) * 24 + hour;
	const data: [number, number, number][] = [];
	for (let row = 0; row < 7; row++) {
		for (let hour = 0; hour < 24; hour++) data.push([hour, row, view.normalizedBuckets[slot(hour, row)]]);
	}
	return {
		dayLabels,
		data,
		tooltip: (hour: number, row: number) =>
			`${dayLabels[row]} ${HOUR_LABELS[hour]}<br/><b>${Math.round(view.rawBuckets[slot(hour, row)] || 0)}</b> ${unit}`
	};
}

export function playtimeLabels() {
	const locale = getLocale();
	const unit = (unit: string, digits = 0) => new Intl.NumberFormat(locale, {
		style: 'unit', unit, unitDisplay: locale === 'en' ? 'narrow' : 'short', minimumFractionDigits: digits, maximumFractionDigits: digits
	}).format;
	const hours = unit('hour');
	const minutes = unit('minute');
	const averageHours = unit('hour', 1);
	const days = unit('day');
	const seconds = unit('second');
	return {
		hours,
		average: (ms: number) => ms < 3600000 ? minutes(ms / 60000) : averageHours(ms / 3600000),
		point: (value: number) => {
			const total = Math.round(value * 60);
			return `${hours(Math.floor(total / 60))} ${minutes(total % 60)}`;
		},
		total: (ms: number) => {
			if (ms === 0) return minutes(0);
			if (ms < 60000) return seconds(Math.round(ms / 5000) * 5);
			const total = Math.floor(ms / 60000);
			const d = Math.floor(total / 1440);
			const h = Math.floor(total / 60) % 24;
			return [d && days(d), h && hours(h), total % 60 && minutes(total % 60)].filter(Boolean).join(' ');
		}
	};
}
