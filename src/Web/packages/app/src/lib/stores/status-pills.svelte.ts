import {
  AidAlgorithm,
  BasalDeliveryOrigin,
  OnBoardSource,
  type Bolus,
  type CarbIntake,
  type MissingTherapySetting,
  type V4OnBoardDetail,
  type V4SummaryResponse,
} from "@nocturne/api-client";
import { aidAlgorithmLabels } from "#lib/components/patient/labels.svelte.js";
import {
  LoopStatus,
  type BasalPillData,
  type COBPillData,
  type IOBPillData,
  type LoopPillData,
} from "#lib/types/status-pills.js";
import { keptSummary } from "./current-glucose-status.svelte";
import { serverTime } from "./server-clock.svelte";
import { DAY_MS } from "./initial-reads";

const MINUTE_MS = 60_000;

/** What the status pills show. A null pill is unknown, never zero. */
export interface StatusPills {
  iob: IOBPillData | null;
  cob: COBPillData | null;
  basal: BasalPillData | null;
  loop: LoopPillData | null;
  /**
   * The settings the server has no IOB without; empty when it has one or lacks it for another
   * reason.
   */
  iobMissingSettings: readonly MissingTherapySetting[];
  /** The settings whose absence leaves the server with no COB. */
  cobMissingSettings: readonly MissingTherapySetting[];
}

interface CareRecords {
  readonly boluses: readonly Bolus[];
  readonly carbIntakes: readonly CarbIntake[];
  lacksRowsSince(sinceMs: number, list: "boluses" | "carbIntakes"): boolean;
  awaitsFirstRead(list: "boluses" | "carbIntakes"): boolean;
}

/** The newest record of the last day that has an amount. */
function newestOfDay<T extends { mills?: number }>(
  records: readonly T[],
  amountOf: (record: T) => number | null | undefined,
  now: number
): { mills: number; amount: number } | undefined {
  let newest: { mills: number; amount: number } | undefined;
  for (const record of records) {
    const mills = record.mills ?? 0;
    const amount = amountOf(record) ?? 0;
    if (amount <= 0 || mills > now || mills <= now - DAY_MS) continue;
    if (!newest || mills > newest.mills) newest = { mills, amount };
  }
  return newest;
}

function pendingRead(records: CareRecords, list: "boluses" | "carbIntakes"): "pending" | undefined {
  return records.awaitsFirstRead(list) ? "pending" : undefined;
}

function algorithmLabel(algorithm: AidAlgorithm | null | undefined): string {
  switch (algorithm) {
    case AidAlgorithm.AndroidAps:
      return "AAPS";
    case AidAlgorithm.None:
    case AidAlgorithm.Unknown:
    case null:
    case undefined:
      return "APS";
    default:
      return aidAlgorithmLabels()[algorithm];
  }
}

function sourceLabel(detail: V4OnBoardDetail): string {
  switch (detail.source) {
    case OnBoardSource.Algorithm:
      return algorithmLabel(detail.algorithm);
    case OnBoardSource.Pump:
      return "Pump";
    default:
      return "Calculated";
  }
}

function holds(served: { holdsUntilMills?: number }, now: number): boolean {
  return now <= (served.holdsUntilMills ?? 0);
}

function iobPill(
  { iob, iobKnown, iobDetail }: V4SummaryResponse,
  records: CareRecords,
  now: number
): IOBPillData | null {
  if (!iobKnown || iob == null || !iobDetail || !holds(iobDetail, now)) return null;
  const last = newestOfDay(records.boluses, (bolus) => bolus.insulin, now);
  const hidden = records.lacksRowsSince(last?.mills ?? now - DAY_MS, "boluses");
  return {
    display: `${iob.toFixed(2)}U`,
    basalIob: iobDetail.basalIob ?? undefined,
    source: sourceLabel(iobDetail),
    device: iobDetail.device ?? undefined,
    lastBolus: hidden
      ? null
      : last
        ? { mills: last.mills, insulin: last.amount }
        : pendingRead(records, "boluses"),
    extendedBolusCountedWhole: iobDetail.extendedBolusCountedWhole === true,
  };
}

function cobPill(
  { cob, cobKnown, cobDetail }: V4SummaryResponse,
  records: CareRecords,
  now: number
): COBPillData | null {
  if (!cobKnown || cob == null || !cobDetail || !holds(cobDetail, now)) return null;
  const last = newestOfDay(records.carbIntakes, (intake) => intake.carbs, now);
  const hidden = records.lacksRowsSince(last?.mills ?? now - DAY_MS, "carbIntakes");
  return {
    display: `${cob}g`,
    source: sourceLabel(cobDetail),
    lastCarbs: hidden
      ? null
      : last
        ? { mills: last.mills, carbs: last.amount }
        : pendingRead(records, "carbIntakes"),
  };
}

const TEMP_ORIGINS: readonly (BasalDeliveryOrigin | undefined)[] = [
  BasalDeliveryOrigin.Algorithm,
  BasalDeliveryOrigin.Manual,
];

/** A pump's own rate comes before a long-acting dose, and the dose before the schedule's rate. */
function basalPill(
  { basal, basalInjection }: V4SummaryResponse,
  now: number
): BasalPillData | null {
  const held = basal && basal.rate != null && holds(basal, now) ? basal : undefined;
  if (basalInjection && (!held || held.origin === BasalDeliveryOrigin.Inferred)) {
    return { display: `${basalInjection.units ?? 0} U`, injection: basalInjection };
  }
  if (!held) return null;

  const rate = held.rate ?? 0;
  const { startMills, endMills } = held;
  return {
    display: `${rate.toFixed(3)}U/h`,
    scheduledBasal: held.scheduledRate ?? undefined,
    activeProfile: held.profileName ?? undefined,
    suspension:
      held.origin === BasalDeliveryOrigin.Suspended
        ? { startTime: startMills ?? undefined }
        : undefined,
    tempBasal: TEMP_ORIGINS.includes(held.origin)
      ? {
          rate,
          startTime: startMills ?? undefined,
          duration:
            startMills != null && endMills != null
              ? Math.round((endMills - startMills) / MINUTE_MS)
              : undefined,
          remaining:
            endMills != null ? Math.max(0, Math.round((endMills - now) / MINUTE_MS)) : undefined,
        }
      : undefined,
  };
}

function loopPill({ loop }: V4SummaryResponse, now: number): LoopPillData | null {
  if (!loop?.cycleMills) return null;
  const { cycleMills, enacted, failure } = loop;
  const reached = (mills: number | undefined) => mills != null && now >= mills;
  const urgent = reached(loop.urgentFromMills);
  const late = urgent || reached(loop.warnFromMills);

  let status: LoopPillData["status"] = late ? LoopStatus.Warning : LoopStatus.Looping;
  if (failure != null) status = LoopStatus.Error;
  else if (loop.enactedUntilMills != null && now <= loop.enactedUntilMills) {
    status = LoopStatus.Enacted;
  }

  return {
    status,
    level: urgent || status === LoopStatus.Error ? "urgent" : late ? "warn" : "none",
    lastLoopTime: cycleMills,
    loopName: loop.dataSource === "rockit" ? "Rockit" : algorithmLabel(loop.algorithm),
    eventualBG: loop.eventualBg ?? undefined,
    eventualIsEstimate: loop.eventualBgIsEstimate ?? false,
    iob: loop.iob ?? undefined,
    cob: loop.cob ?? undefined,
    failure: failure ?? undefined,
    failureReason: loop.failureReason ?? undefined,
    lastEnacted: enacted
      ? {
          time: enacted.mills ?? cycleMills,
          type: enacted.bolusVolume
            ? "bolus"
            : enacted.rate === 0 && enacted.duration === 0
              ? "cancel"
              : "temp_basal",
          rate: enacted.rate ?? undefined,
          duration: enacted.duration ?? undefined,
          bolusVolume: enacted.bolusVolume ?? undefined,
        }
      : undefined,
  };
}

/** The pills for a summary at `now` by the server's clock; everything is unknown without one. */
export function pillsOf(
  summary: V4SummaryResponse | undefined,
  records: CareRecords,
  now: number
): StatusPills {
  return {
    iob: summary ? iobPill(summary, records, now) : null,
    cob: summary ? cobPill(summary, records, now) : null,
    basal: summary ? basalPill(summary, now) : null,
    loop: summary ? loopPill(summary, now) : null,
    iobMissingSettings: summary?.iobMissingSettings ?? [],
    cobMissingSettings: summary?.cobMissingSettings ?? [],
  };
}

interface PillSource extends CareRecords {
  /** The summary the document came with, shown until the page has its own. */
  readonly firstSummary: V4SummaryResponse | null;
}

/** The status pills as of `now` by this device's clock. Reactive to the summary and the records. */
export function statusPills(source: PillSource, now: number): StatusPills {
  return pillsOf(keptSummary() ?? source.firstSummary ?? undefined, source, serverTime(now));
}
