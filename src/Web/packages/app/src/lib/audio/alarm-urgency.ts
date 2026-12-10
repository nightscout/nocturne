import { AlarmUrgency } from "#lib/api/index.js";

/** Orders urgencies: a higher rank is more urgent. */
export const URGENCY_RANK: Record<AlarmUrgency, number> = {
  [AlarmUrgency.Warning]: 0,
  [AlarmUrgency.Urgent]: 1,
};
