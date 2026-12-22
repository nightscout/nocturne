import { hasId, markGlucoseRuns, type TransformedChartData } from "@nocturne/charts/core";
import { missingInEither } from "./missing-therapy-setting.svelte.js";

// The greater of two values either half may lack.
const highestOf = (a: number | null, b: number | null): number | null =>
  a == null ? b : b == null ? a : Math.max(a, b);

/**
 * Swap the window starting at `startTime` for a fresh fetch of it, leaving older rows alone. Rows
 * inside the window that the server no longer returns (a deleted or moved treatment) do not
 * survive. Markers keyed by id also drop an older copy of an id the fresh set holds, so a treatment
 * moved from before `startTime` into the window is not drawn twice. One moved out of the window
 * disappears until the next full load: fresh rows before `startTime` are ignored. A span is kept
 * only when it ended at or before `startTime`; one that reaches into the window comes from the
 * fresh load alone.
 */
export function replaceWindow(
  current: TransformedChartData,
  recent: TransformedChartData,
  startTime: number
): TransformedChartData {
  const ms = (value: unknown) => (value instanceof Date ? value.getTime() : Number(value));
  const swap = <T>(
    older: T[],
    fresh: T[],
    timeOf: (item: T) => unknown,
    idOf?: (item: T) => unknown
  ): T[] => {
    const keptFresh = fresh
      .filter((item) => ms(timeOf(item)) >= startTime)
      .sort((a, b) => ms(timeOf(a)) - ms(timeOf(b)));
    const freshIds = new Set(idOf ? keptFresh.map((item) => idOf(item)).filter(hasId) : []);
    return [
      ...older.filter((item) => {
        if (ms(timeOf(item)) >= startTime) return false;
        const id = idOf?.(item);
        return !(hasId(id) && freshIds.has(id));
      }),
      ...keptFresh,
    ];
  };
  // An offset marker sits on its meal's side of the window, because the server sends it
  // only with its meal, so it is kept or replaced along with that meal whatever its own time.
  const swapCarbMarkers = (
    older: TransformedChartData["carbMarkers"],
    fresh: TransformedChartData["carbMarkers"]
  ) => {
    const anchorOf = (rows: typeof older) => {
      const mealTimes = new Map(
        rows
          .filter((m) => !m.isOffset && hasId(m.treatmentId))
          .map((m) => [m.treatmentId, ms(m.time)])
      );
      return (m: (typeof rows)[number]) =>
        (m.isOffset ? mealTimes.get(m.treatmentId) : undefined) ?? ms(m.time);
    };
    const freshAnchor = anchorOf(fresh);
    const keptFresh = fresh
      .filter((m) => freshAnchor(m) >= startTime)
      .sort((a, b) => ms(a.time) - ms(b.time));
    const freshMeals = new Set(
      keptFresh
        .filter((m) => !m.isOffset)
        .map((m) => m.treatmentId)
        .filter(hasId)
    );
    const olderAnchor = anchorOf(older);
    return [
      ...older.filter(
        (m) =>
          olderAnchor(m) < startTime && !(hasId(m.treatmentId) && freshMeals.has(m.treatmentId))
      ),
      ...keptFresh,
    ];
  };
  // The server sends every span that reaches into the window, so an older span that does is
  // dropped: it was deleted, moved, or came back under another key. One that ended at `startTime`
  // is also sent again, so it is drawn once only because the fresh copy replaces it by id; the
  // rule relies on every span having an id. A list the server cuts at the window's start
  // (`clippedAtStart`: profile segments) never sends the part before `startTime`, so an older
  // span that starts before it is kept, cut to end there, unless the fresh load names its id.
  const swapSpans = <T extends { id?: unknown; startTime: Date; endTime?: Date | null }>(
    older: T[],
    fresh: T[],
    { clippedAtStart = false } = {}
  ): T[] => {
    const freshIds = new Set(fresh.map((s) => s.id).filter(hasId));
    const kept = older
      .filter((s) => !(hasId(s.id) && freshIds.has(s.id)))
      .flatMap((s): T[] => {
        if (s.endTime != null && s.endTime.getTime() <= startTime) return [s];
        return clippedAtStart && s.startTime.getTime() < startTime
          ? [{ ...s, endTime: new Date(startTime) }]
          : [];
      });
    return [...kept, ...[...fresh].sort((a, b) => a.startTime.getTime() - b.startTime.getTime())];
  };
  const peak = (floor: number, values: Iterable<number | null | undefined>) =>
    Math.max(floor, ...Array.from(values, (v) => v ?? 0));
  const trough = (ceiling: number, values: Iterable<number | null | undefined>) =>
    Array.from(values, (v) => v ?? 0).reduce((low, v) => Math.min(low, v), ceiling);

  const glucoseGapLimitMinutes = Math.max(
    current.glucoseGapLimitMinutes,
    recent.glucoseGapLimitMinutes
  );
  const glucoseData = markGlucoseRuns(
    swap(current.glucoseData, recent.glucoseData, (p) => p.time),
    glucoseGapLimitMinutes
  );
  const invalidGlucoseData = swap(
    current.invalidGlucoseData,
    recent.invalidGlucoseData,
    (p) => p.time
  );
  const iobSeries = swap(current.iobSeries, recent.iobSeries, (p) => p.time);
  const cobSeries = swap(current.cobSeries, recent.cobSeries, (p) => p.time);
  const basalSeries = swap(current.basalSeries, recent.basalSeries, (p) => p.timestamp);

  return {
    iobSeries,
    cobSeries,
    basalSeries,
    glucoseData,
    glucoseGapLimitMinutes,
    invalidGlucoseData,
    bolusMarkers: swap(
      current.bolusMarkers,
      recent.bolusMarkers,
      (p) => p.time,
      (p) => p.treatmentId
    ),
    carbMarkers: swapCarbMarkers(current.carbMarkers, recent.carbMarkers),
    deviceEventMarkers: swap(
      current.deviceEventMarkers,
      recent.deviceEventMarkers,
      (p) => p.time,
      (p) => p.treatmentId
    ),
    bgCheckMarkers: swap(
      current.bgCheckMarkers,
      recent.bgCheckMarkers,
      (p) => p.time,
      (p) => p.treatmentId
    ),
    fluidMarkers: swap(current.fluidMarkers, recent.fluidMarkers, (p) => p.time),
    systemEventMarkers: swap(
      current.systemEventMarkers,
      recent.systemEventMarkers,
      (p) => p.time,
      (p) => p.id
    ),
    trackerMarkers: swap(
      current.trackerMarkers,
      recent.trackerMarkers,
      (p) => p.time,
      (p) => p.id
    ),
    basalInjectionMarkers: swap(
      current.basalInjectionMarkers,
      recent.basalInjectionMarkers,
      (p) => p.time,
      (p) => p.id
    ),
    pumpModeSpans: swapSpans(current.pumpModeSpans, recent.pumpModeSpans),
    profileSpans: swapSpans(current.profileSpans, recent.profileSpans, { clippedAtStart: true }),
    overrideSpans: swapSpans(current.overrideSpans, recent.overrideSpans),
    temporaryTargetSpans: swapSpans(current.temporaryTargetSpans, recent.temporaryTargetSpans),
    activitySpans: swapSpans(current.activitySpans, recent.activitySpans),
    dataExclusionSpans: swapSpans(current.dataExclusionSpans, recent.dataExclusionSpans),
    tempBasalSpans: swapSpans(current.tempBasalSpans, recent.tempBasalSpans),
    basalDeliverySpans: swapSpans(current.basalDeliverySpans, recent.basalDeliverySpans),
    lastPumpSyncMills: highestOf(current.lastPumpSyncMills, recent.lastPumpSyncMills),
    thresholds: current.thresholds,
    maxIob: peak(
      recent.maxIob,
      iobSeries.map((p) => p.value)
    ),
    minIob: trough(
      recent.minIob,
      iobSeries.map((p) => p.value)
    ),
    maxCob: peak(
      recent.maxCob,
      cobSeries.map((p) => p.value)
    ),
    noInsulinActionTime: iobSeries.some((p) => p.value === null),
    cobMissingSettings: cobSeries.some((p) => p.value === null)
      ? missingInEither(recent.cobMissingSettings, current.cobMissingSettings)
      : [],
    maxBasalRate: peak(
      recent.maxBasalRate,
      basalSeries.map((p) => Math.max(p.rate ?? 0, p.scheduledRate ?? 0))
    ),
  };
}
