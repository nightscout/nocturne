import type { DashboardChartDataDto } from "./dto.js";
import { resolveChartColor, getGlucoseColor } from "./colors.js";
import { resolveChartThresholds } from "./thresholds.js";
import { drawnBasal } from "./view/basal-presentation.js";

/**
 * Transform the API's DashboardChartData into the shape consumed by chart components. Converts
 * mills timestamps to Date objects and resolves chart colors to CSS variables. Glucose values are
 * kept in mg/dL; unit conversion to mmol/L is applied at the display layer (Y-axis labels,
 * tooltips).
 *
 * This is the single source of truth for API → chart component transformation. Used by both the
 * remote function (client-side fetch) and SSR page load.
 */
export function transformChartData(data: DashboardChartDataDto) {
  const mapSpans = (spans: typeof data.pumpModeSpans) =>
    (spans ?? []).map((s) => ({
      id: s.id,
      kind: s.kind,
      category: s.category,
      state: s.state,
      startTime: new Date(s.startMills ?? 0),
      endTime: s.endMills != null ? new Date(s.endMills) : null,
      color: resolveChartColor(s.color ?? "muted-foreground"),
      metadata: s.metadata,
      profileActivation: s.profileActivation,
    }));

  const thresholds = resolveChartThresholds(data.thresholds);
  const toGlucosePoint = (p: NonNullable<typeof data.glucoseData>[number]) => ({
    time: new Date(p.time ?? 0),
    sgv: p.sgv ?? 0,
    direction: p.direction,
    dataSource: p.dataSource,
    startsRun: p.startsRun === true,
    ...(p.outsideSensorRange ? { outsideSensorRange: p.outsideSensorRange } : {}),
    ...(p.unsmoothedBehindMgdl == null ? {} : { unsmoothed: p.unsmoothedBehindMgdl }),
    color: getGlucoseColor(p.sgv ?? 0, thresholds),
  });

  return {
    withheldCategories: data.withheldCategories ?? [],
    iobSeries: (data.iobSeries ?? []).map((p) => ({
      time: new Date(p.timestamp ?? 0),
      value: p.value ?? null,
      ...(p.extendedBolusCountedWhole ? { extendedBolusCountedWhole: true } : {}),
    })),
    cobSeries: (data.cobSeries ?? []).map((p) => ({
      time: new Date(p.timestamp ?? 0),
      value: p.value ?? null,
    })),
    basalSeries: (data.basalSeries ?? []).map(drawnBasal).map((p) => ({
      timestamp: p.timestamp,
      rate: p.rate,
      scheduledRate: p.scheduledRate,
      extendedBolusRate: p.extendedBolusRate,
      origin: p.origin,
      countedByBolus: p.countedByBolus && {
        insulin: p.countedByBolus.insulin ?? 0,
        time: new Date(p.countedByBolus.time ?? 0),
      },
      fillColor: resolveChartColor(p.fillColor ?? "insulin-basal"),
      strokeColor: resolveChartColor(p.strokeColor ?? "insulin-basal"),
    })),
    maxBasalRate: data.maxBasalRate,
    maxIob: data.maxIob,
    minIob: data.minIob,
    maxCob: data.maxCob,
    iobMissingSettings: data.iobMissingSettings ?? [],
    cobMissingSettings: data.cobMissingSettings ?? [],

    glucoseData: (data.glucoseData ?? []).map(toGlucosePoint),
    invalidGlucoseData: (data.invalidGlucoseData ?? []).map(toGlucosePoint),
    glucoseGapLimitMinutes: data.glucoseGapLimitMinutes ?? 0,
    thresholds,

    bolusMarkers: (data.bolusMarkers ?? []).map((m) => ({
      ...m,
      time: new Date(m.time ?? 0),
    })),
    carbMarkers: (data.carbMarkers ?? []).map((m) => ({
      ...m,
      time: new Date(m.time ?? 0),
    })),
    deviceEventMarkers: (data.deviceEventMarkers ?? []).map((m) => ({
      ...m,
      time: new Date(m.time ?? 0),
      color: resolveChartColor(m.color ?? "muted-foreground"),
    })),

    basalInjectionMarkers: (data.basalInjectionMarkers ?? []).map((m) => ({
      id: m.id ?? "",
      time: new Date(m.time ?? 0),
      units: m.units ?? 0,
      insulinName: m.insulinName,
    })),

    fluidMarkers: (data.fluidMarkers ?? []).map((m) => ({
      time: new Date(m.time ?? 0),
      volumeMl: m.volumeMl ?? 0,
    })),

    bgCheckMarkers: (data.bgCheckMarkers ?? []).map((m) => ({
      time: new Date(m.time ?? 0),
      glucose: m.glucose ?? 0,
      glucoseType: m.glucoseType,
      treatmentId: m.treatmentId,
      recordId: m.recordId,
    })),

    notes: (data.notes ?? []).map((n) => ({
      id: n.id ?? "",
      time: new Date(n.time ?? 0),
      text: n.text ?? "",
      author: n.author,
      standsAlone: n.standsAlone === true,
    })),

    pumpModeSpans: mapSpans(data.pumpModeSpans),
    profileSpans: mapSpans(data.profileSpans),
    overrideSpans: mapSpans(data.overrideSpans),
    temporaryTargetSpans: (data.temporaryTargetSpans ?? []).map((t) => ({
      id: t.id ?? "",
      startTime: new Date(t.startMills ?? 0),
      endTime: t.endMills != null ? new Date(t.endMills) : null,
      low: t.low ?? 0,
      high: t.high ?? 0,
      reason: t.reason ?? null,
    })),
    activitySpans: mapSpans(data.activitySpans),
    dataExclusionSpans: mapSpans(data.dataExclusionSpans),
    tempBasalSpans: mapSpans(data.tempBasalSpans),
    basalDeliverySpans: (data.basalDeliverySpans ?? []).map(drawnBasal).map((s) => ({
      ...s,
      startTime: new Date(s.startMills ?? 0),
      endTime: s.endMills != null ? new Date(s.endMills) : null,
      fillColor: resolveChartColor(s.fillColor ?? "insulin-basal"),
      strokeColor: resolveChartColor(s.strokeColor ?? "insulin-basal"),
    })),
    lastPumpSyncMills: data.lastPumpSyncMills ?? null,

    systemEventMarkers: (data.systemEventMarkers ?? []).map((e) => ({
      ...e,
      time: new Date(e.time ?? 0),
      color: resolveChartColor(e.color ?? "muted-foreground"),
    })),

    trackerMarkers: (data.trackerMarkers ?? []).map((t) => ({
      ...t,
      time: new Date(t.time ?? 0),
      color: resolveChartColor(t.color ?? "muted-foreground"),
    })),
  };
}

export type TransformedChartData = ReturnType<typeof transformChartData>;
