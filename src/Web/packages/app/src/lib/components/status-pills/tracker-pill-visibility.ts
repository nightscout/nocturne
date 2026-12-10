import type {
  LegacyConsumableKind,
  LegacyFallbackDto,
  TrackerDefinitionDto,
  TrackerInstanceDto,
} from "#lib/api/index.js";
import { DashboardVisibility, NotificationUrgency } from "#lib/api/index.js";
import { reachedUrgency } from "#lib/components/trackers/schedule.js";
import { urgencyRank } from "#lib/utils/notification-urgency.js";

/** The step a pill waits for before it appears; null for always, undefined for never. */
const SHOWN_FROM: Record<DashboardVisibility, NotificationUrgency | null | undefined> = {
  [DashboardVisibility.Off]: undefined,
  [DashboardVisibility.Always]: null,
  [DashboardVisibility.Info]: NotificationUrgency.Info,
  [DashboardVisibility.Warn]: NotificationUrgency.Warn,
  [DashboardVisibility.Hazard]: NotificationUrgency.Hazard,
  [DashboardVisibility.Urgent]: NotificationUrgency.Urgent,
};

export function trackerDefinition(
  instance: TrackerInstanceDto,
  definitions: readonly TrackerDefinitionDto[]
): TrackerDefinitionDto | undefined {
  return definitions.find((d) => d.id === instance.definitionId);
}

/** The legacy fallbacks the user has not hidden; each always shows a pill, as a new tracker does. */
export function visibleLegacyFallbacks(
  fallbacks: readonly LegacyFallbackDto[],
  hidden: readonly LegacyConsumableKind[]
): LegacyFallbackDto[] {
  return fallbacks.filter((fallback) => fallback.kind && !hidden.includes(fallback.kind));
}

/** The instances whose definition shows a pill on the dashboard at `now`. */
export function visibleTrackerInstances(
  instances: readonly TrackerInstanceDto[],
  definitions: readonly TrackerDefinitionDto[],
  now: number
): TrackerInstanceDto[] {
  return instances.filter((instance) => {
    const def = trackerDefinition(instance, definitions);
    if (!def) return false;
    const shownFrom = SHOWN_FROM[def.dashboardVisibility ?? DashboardVisibility.Always];
    if (shownFrom === undefined) return false;
    if (shownFrom === null) return true;
    return urgencyRank(reachedUrgency(instance, now)) >= urgencyRank(shownFrom);
  });
}

/** Whether a tracker or legacy age among these has reached a warning or a more urgent step at `now`. */
export function anyReachedWarning(
  scheduled: readonly (TrackerInstanceDto | LegacyFallbackDto)[],
  now: number
): boolean {
  return scheduled.some(
    (item) => urgencyRank(reachedUrgency(item, now)) >= urgencyRank(NotificationUrgency.Warn)
  );
}
