import { NotificationUrgency } from "#lib/api/index.js";

const URGENCY_ORDER: readonly NotificationUrgency[] = [
  NotificationUrgency.Info,
  NotificationUrgency.Warn,
  NotificationUrgency.Hazard,
  NotificationUrgency.Urgent,
];

/**
 * Orders notification urgencies: a higher rank is more urgent, and no urgency
 * is -1.
 */
export function urgencyRank(
  urgency: NotificationUrgency | null | undefined
): number {
  return urgency ? URGENCY_ORDER.indexOf(urgency) : -1;
}

/** Negative when `a` is less urgent than `b`, positive when more, 0 when equal. */
export function compareUrgency(
  a: NotificationUrgency | null | undefined,
  b: NotificationUrgency | null | undefined
): number {
  return urgencyRank(a) - urgencyRank(b);
}
