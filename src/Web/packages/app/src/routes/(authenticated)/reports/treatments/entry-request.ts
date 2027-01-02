/**
 * Maps the edit dialog's v4 _domain_ record (mills-first, with a resolved insulinContext) onto the
 * backend-generated _request_ DTO shapes consumed by `createEntry` / `updateEntry`. Those commands
 * validate the result against the generated Zod schemas, which are strict (unknown keys are
 * rejected) and expect an ISO `timestamp` rather than `mills` — so the shaping happens here, once,
 * in one place.
 */
import { BolusType } from "#lib/api/index.js";
import {
  noteSent,
  toUpdateRequest,
  unchangedFields,
} from "#lib/components/entries/entry-update-request.js";
import { utcOffsetAt } from "#lib/utils/timezone.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";

const APP = "Nocturne Web";

/** Fields shared by every v4 create request. */
function common(data: EntryRecord["data"], timeZone: string) {
  const mills = data.mills ?? Date.now();
  return {
    timestamp: new Date(mills).toISOString(),
    utcOffset: data.utcOffset ?? utcOffsetAt(mills, timeZone),
    app: APP,
  };
}

/** The API refuses a record without its amount, which the dialog holds. */
function stated(amount: number | null | undefined): number {
  if (amount == null) throw new Error("The record has no amount");
  return amount;
}

/**
 * Build the `{ kind, data }` payload for `createEntry`. A record without an offset of its own gets
 * that of `timeZone`, the patient's, at its time.
 */
export function toCreateEntryInput(record: EntryRecord, timeZone: string) {
  switch (record.kind) {
    case "bolus": {
      const d = record.data;
      return {
        kind: "bolus" as const,
        data: {
          ...common(d, timeZone),
          insulin: stated(d.insulin),
          programmed: d.programmed,
          delivered: d.delivered,
          bolusType: d.bolusType ?? undefined,
          duration: d.duration,
          immediateInsulin: d.bolusType === BolusType.Dual ? d.immediateInsulin : undefined,
          automatic: d.automatic,
          insulinType: d.insulinType || undefined,
          patientInsulinId: d.insulinContext?.patientInsulinId,
          correlationId: d.correlationId,
        },
      };
    }
    case "carbs": {
      const d = record.data;
      return {
        kind: "carbs" as const,
        data: {
          ...common(d, timeZone),
          carbs: stated(d.carbs),
          carbTime: d.carbTime,
          absorptionTime: d.absorptionTime,
          correlationId: d.correlationId,
        },
      };
    }
    case "bgCheck": {
      const d = record.data;
      return {
        kind: "bgCheck" as const,
        data: {
          ...common(d, timeZone),
          glucose: stated(d.glucose),
          units: d.units,
          glucoseType: d.glucoseType,
        },
      };
    }
    case "note": {
      const d = record.data;
      return {
        kind: "note" as const,
        data: {
          ...common(d, timeZone),
          text: d.text || undefined,
          eventType: d.eventType || undefined,
          isAnnouncement: d.isAnnouncement,
        },
      };
    }
    case "deviceEvent": {
      const d = record.data;
      return {
        kind: "deviceEvent" as const,
        data: {
          ...common(d, timeZone),
          eventType: d.eventType,
          notes: d.notes || undefined,
        },
      };
    }
    case "basalInjection": {
      const d = record.data;
      return {
        kind: "basalInjection" as const,
        data: {
          ...common(d, timeZone),
          patientInsulinId: d.insulinContext?.patientInsulinId,
          units: stated(d.units),
          notes: d.notes || undefined,
          correlationId: d.correlationId,
        },
      };
    }
  }
}

/** The `{ kind, id, data }` payload for `updateEntry`, of `record` as the person left `opened`. */
export function toUpdateEntryInput(record: EntryRecord, opened: EntryRecord) {
  const input = updateInput(record);
  const unchanged = unchangedFields(input.data, opened);
  noteSent(input.data, opened);
  Object.assign(input.data, { unchanged });
  return input;
}

function updateInput(record: EntryRecord) {
  const id = record.data.id ?? "";
  switch (record.kind) {
    case "bolus":
      return {
        kind: "bolus" as const,
        id,
        data: { ...toUpdateRequest.bolus(record.data), insulin: stated(record.data.insulin) },
      };
    case "carbs":
      return {
        kind: "carbs" as const,
        id,
        data: { ...toUpdateRequest.carbs(record.data), carbs: stated(record.data.carbs) },
      };
    case "bgCheck":
      return {
        kind: "bgCheck" as const,
        id,
        data: { ...toUpdateRequest.bgCheck(record.data), glucose: stated(record.data.glucose) },
      };
    case "note":
      return { kind: "note" as const, id, data: toUpdateRequest.note(record.data) };
    case "deviceEvent":
      return { kind: "deviceEvent" as const, id, data: toUpdateRequest.deviceEvent(record.data) };
    case "basalInjection":
      return {
        kind: "basalInjection" as const,
        id,
        data: toUpdateRequest.basalInjection({
          ...record.data,
          units: stated(record.data.units),
        }),
      };
  }
}
