import {
  LatestRecordType,
  RecordHiddenReason,
  SyncDataType,
  type ApsSnapshot,
  type BGCheck,
  type BasalInjection,
  type BodyWeight,
  type Bolus,
  type CarbIntake,
  type DeviceEvent,
  type FluidIntake,
  type HeartRate,
  type LatestRecord,
  type MeterGlucose,
  type Note,
  type ProfileActivationDto,
  type PumpSnapshot,
  type SensorGlucose,
  type StateSpan,
  type StepCount,
  type TempBasal,
  type UploaderSnapshot,
} from "@nocturne/api-client";
import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
import { entryLabel } from "#lib/utils/entry-summary.svelte.js";
import {
  bgLabel,
  bgText,
  formatCarbDisplay,
  formatInsulinDisplay,
  formatNumber,
  wholePercent,
} from "#lib/utils/formatting.js";

/** The heading of a list of records. Built per call, as `dataTypeLabel` is. */
export function latestRecordTypeLabel(type: LatestRecordType): string {
  switch (type) {
    case LatestRecordType.SensorGlucose:
      return dataTypeLabel(SyncDataType.Glucose);
    case LatestRecordType.MeterGlucose:
      return dataTypeLabel(SyncDataType.ManualBG);
    case LatestRecordType.Calibration:
      return dataTypeLabel(SyncDataType.Calibrations);
    case LatestRecordType.Bolus:
      return dataTypeLabel(SyncDataType.Boluses);
    case LatestRecordType.CarbIntake:
      return dataTypeLabel(SyncDataType.CarbIntake);
    case LatestRecordType.BolusCalculation:
      return dataTypeLabel(SyncDataType.BolusCalculations);
    case LatestRecordType.DeviceEvent:
      return dataTypeLabel(SyncDataType.DeviceEvents);
    case LatestRecordType.BGCheck:
      return dataTypeLabel(SyncDataType.BGChecks);
    case LatestRecordType.Note:
      return dataTypeLabel(SyncDataType.Notes);
    case LatestRecordType.TempBasal:
      return dataTypeLabel(SyncDataType.TempBasals);
    case LatestRecordType.BasalInjection:
      return dataTypeLabel(SyncDataType.BasalInjections);
    case LatestRecordType.StateSpan:
      return dataTypeLabel(SyncDataType.StateSpans);
    case LatestRecordType.HeartRate:
      return dataTypeLabel(SyncDataType.HeartRate);
    case LatestRecordType.StepCount:
      return dataTypeLabel(SyncDataType.Steps);
    case LatestRecordType.FluidIntake:
      return dataTypeLabel(SyncDataType.Hydration);
    case LatestRecordType.BodyWeight:
      return dataTypeLabel(SyncDataType.BodyWeight);
    case LatestRecordType.ApsSnapshot:
      return "Loop status";
    case LatestRecordType.PumpSnapshot:
      return "Pump status";
    case LatestRecordType.UploaderSnapshot:
      return "Uploader status";
    case LatestRecordType.SensorStateReport:
      return "Sensor status";
    case LatestRecordType.DeviceStatusExtras:
      return "Other device status";
    case LatestRecordType.ProfileActivation:
      return "Profile switches";
  }
}

export function hiddenReasonText(reason: RecordHiddenReason): string {
  switch (reason) {
    case RecordHiddenReason.CopyOfAnother:
      return "Not shown in the app: another source sent the same record.";
    case RecordHiddenReason.OtherStreamUsed:
      return "Not shown in the app: Nocturne uses the glucose of another source for this time.";
  }
}

const units = (value: number) => `${formatInsulinDisplay(value)}U`;

/** The values that name a record in one line. Empty for a type whose stored values say it better. */
export function latestRecordSummary(type: LatestRecordType, record: LatestRecord): string {
  const parts: (string | undefined | false)[] = [];
  switch (type) {
    case LatestRecordType.SensorGlucose:
    case LatestRecordType.MeterGlucose: {
      const { mgdl }: SensorGlucose | MeterGlucose = record.record;
      parts.push(mgdl != null && `${bgText(mgdl)} ${bgLabel()}`);
      break;
    }
    case LatestRecordType.Bolus: {
      const data: Bolus = record.record;
      return entryLabel({ kind: "bolus", data });
    }
    case LatestRecordType.CarbIntake: {
      const data: CarbIntake = record.record;
      return entryLabel({ kind: "carbs", data });
    }
    case LatestRecordType.BGCheck: {
      const data: BGCheck = record.record;
      return entryLabel({ kind: "bgCheck", data });
    }
    case LatestRecordType.Note: {
      const data: Note = record.record;
      return entryLabel({ kind: "note", data });
    }
    case LatestRecordType.DeviceEvent: {
      const data: DeviceEvent = record.record;
      return entryLabel({ kind: "deviceEvent", data });
    }
    case LatestRecordType.BasalInjection: {
      const data: BasalInjection = record.record;
      return entryLabel({ kind: "basalInjection", data });
    }
    case LatestRecordType.TempBasal: {
      const { rate }: TempBasal = record.record;
      parts.push(rate != null && `${units(rate)}/h`);
      break;
    }
    case LatestRecordType.ApsSnapshot: {
      const { iob, cob }: ApsSnapshot = record.record;
      parts.push(
        iob != null && `IOB ${units(iob)}`,
        cob != null && `COB ${formatCarbDisplay(cob)}g`
      );
      break;
    }
    case LatestRecordType.PumpSnapshot: {
      const { reservoir, batteryPercent }: PumpSnapshot = record.record;
      parts.push(
        reservoir != null && `Reservoir ${units(reservoir)}`,
        batteryPercent != null && `Battery ${wholePercent(batteryPercent)}`
      );
      break;
    }
    case LatestRecordType.UploaderSnapshot: {
      const { name, battery }: UploaderSnapshot = record.record;
      parts.push(name, battery != null && `Battery ${wholePercent(battery)}`);
      break;
    }
    case LatestRecordType.StateSpan: {
      const { category, state }: StateSpan = record.record;
      parts.push(category, state);
      break;
    }
    case LatestRecordType.ProfileActivation: {
      const { baseProfileName }: ProfileActivationDto = record.record;
      parts.push(baseProfileName);
      break;
    }
    case LatestRecordType.HeartRate: {
      const { bpm }: HeartRate = record.record;
      parts.push(bpm != null && `${formatNumber(bpm)} bpm`);
      break;
    }
    case LatestRecordType.StepCount: {
      const { metric }: StepCount = record.record;
      parts.push(metric != null && formatNumber(metric));
      break;
    }
    case LatestRecordType.FluidIntake: {
      const { volumeMl }: FluidIntake = record.record;
      parts.push(volumeMl != null && `${formatNumber(volumeMl)} ml`);
      break;
    }
    case LatestRecordType.BodyWeight: {
      const { weightKg }: BodyWeight = record.record;
      parts.push(weightKg != null && `${formatNumber(weightKg)} kg`);
      break;
    }
    case LatestRecordType.Calibration:
    case LatestRecordType.BolusCalculation:
    case LatestRecordType.SensorStateReport:
    case LatestRecordType.DeviceStatusExtras:
      break;
  }
  return parts.filter(Boolean).join(" · ");
}
