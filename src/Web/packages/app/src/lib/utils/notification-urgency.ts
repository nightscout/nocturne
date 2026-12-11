import { NotificationUrgency } from "@nocturne/api-client";

const URGENCY_RANK: Record<NotificationUrgency, number> = {
  [NotificationUrgency.Info]: 0,
  [NotificationUrgency.Warn]: 1,
  [NotificationUrgency.Hazard]: 2,
  [NotificationUrgency.Urgent]: 3,
};

/**
 * Orders notification urgencies: a higher rank is more urgent, and no urgency
 * is -1.
 */
export function urgencyRank(
  urgency: NotificationUrgency | null | undefined
): number {
  return urgency ? (URGENCY_RANK[urgency] ?? -1) : -1;
}

/** Negative when `a` is less urgent than `b`, positive when more, 0 when equal. */
export function compareUrgency(
  a: NotificationUrgency | null | undefined,
  b: NotificationUrgency | null | undefined
): number {
  return urgencyRank(a) - urgencyRank(b);
}

/** Every urgency, least urgent first. */
export const URGENCIES_BY_RANK: readonly NotificationUrgency[] =
  Object.values(NotificationUrgency).sort(compareUrgency);
