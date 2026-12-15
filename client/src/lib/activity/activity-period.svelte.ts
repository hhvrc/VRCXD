// The Activity tab's period, in days ('0' is all time). The original keeps it on its user dialog
// store (activityPeriodDays), so the choice holds for every user opened until the app is closed.
export const activityPeriod = $state({ days: '30' });
