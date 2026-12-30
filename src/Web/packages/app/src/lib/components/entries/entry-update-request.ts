/**
 * The update request of a stored entry. The v4 update endpoints replace the record with the
 * request, so a field left out is cleared: every dialog that edits an entry builds its request
 * here, from the whole stored record with the person's changes laid over it. A field they cleared
 * is empty in that record, and is left out.
 */
import { BolusType } from "#lib/api/index.js";
import type {
  BasalInjection,
  BGCheck,
  Bolus,
  CarbIntake,
  DeviceEvent,
  Note,
  UpdateBasalInjectionRequest,
  UpdateBolusRequest,
  UpdateCarbIntakeRequest,
  UpsertBGCheckRequest,
  UpsertDeviceEventRequest,
  UpsertNoteRequest,
} from "#lib/api/index.js";
import type { EntryCategoryId, EntryRecord } from "#lib/constants/entry-categories.js";

interface Requests {
  bolus: UpdateBolusRequest;
  carbs: UpdateCarbIntakeRequest;
  bgCheck: UpsertBGCheckRequest;
  note: UpsertNoteRequest;
  deviceEvent: UpsertDeviceEventRequest;
  basalInjection: UpdateBasalInjectionRequest;
}

/**
 * The request fields an update does not send: the server keeps the stored value of the first ones,
 * and reads `recordId` and `isRepeat` from a create only. The dialog that asks for a `site` adds
 * it.
 */
export const NOT_SENT = {
  bolus: ["correlationId", "patientDeviceId"],
  carbs: ["correlationId"],
  bgCheck: ["syncIdentifier", "recordId", "isRepeat"],
  note: ["correlationId", "syncIdentifier", "recordId", "isRepeat"],
  deviceEvent: ["patientDeviceId", "syncIdentifier", "recordId", "isRepeat", "site"],
  basalInjection: ["correlationId"],
} as const satisfies { [K in EntryCategoryId]: readonly (keyof Requests[K])[] };

/**
 * The amounts the API refuses a request without. Here they can be missing: a dialog renders the
 * form of a record whose save it holds for that.
 */
type HeldAmount = "insulin" | "carbs" | "glucose";

/** The other fields, none optional: one added to a request does not compile until it is mapped. */
type UpdateRequest<K extends EntryCategoryId> = {
  [F in Exclude<keyof Requests[K], (typeof NOT_SENT)[K][number]>]:
    | Requests[K][F]
    | (F extends HeldAmount ? undefined : never);
};

function header(data: EntryRecord["data"]) {
  return {
    timestamp: data.mills == null ? data.timestamp : new Date(data.mills).toISOString(),
    utcOffset: data.utcOffset,
    device: data.device || undefined,
    app: data.app || undefined,
    dataSource: data.dataSource || undefined,
  };
}

export const toUpdateRequest = {
  bolus: (data: Bolus): UpdateRequest<"bolus"> => ({
    ...header(data),
    insulin: data.insulin,
    programmed: data.programmed,
    delivered: data.delivered,
    automatic: data.automatic,
    duration: data.duration,
    immediateInsulin: data.bolusType === BolusType.Dual ? data.immediateInsulin : undefined,
    insulinType: data.insulinType || undefined,
    patientInsulinId: data.insulinContext?.patientInsulinId,
    unabsorbed: data.unabsorbed,
    bolusCalculationId: data.bolusCalculationId,
    apsSnapshotId: data.apsSnapshotId,
  }),
  carbs: (data: CarbIntake): UpdateRequest<"carbs"> => ({
    ...header(data),
    carbs: data.carbs,
    carbTime: data.carbTime,
    absorptionTime: data.absorptionTime,
    fatGrams: data.fatGrams,
    proteinGrams: data.proteinGrams,
  }),
  bgCheck: (data: BGCheck): UpdateRequest<"bgCheck"> => ({
    ...header(data),
    glucose: data.glucose,
    units: data.units,
    glucoseType: data.glucoseType,
  }),
  note: (data: Note): UpdateRequest<"note"> => ({
    ...header(data),
    text: data.text || undefined,
    eventType: data.eventType || undefined,
    isAnnouncement: data.isAnnouncement,
  }),
  deviceEvent: (data: DeviceEvent): UpdateRequest<"deviceEvent"> => ({
    ...header(data),
    eventType: data.eventType,
    notes: data.notes || undefined,
  }),
  basalInjection: (data: BasalInjection & { units: number }): UpdateRequest<"basalInjection"> => ({
    ...header(data),
    patientInsulinId: data.insulinContext?.patientInsulinId,
    units: data.units,
    notes: data.notes || undefined,
  }),
};

/** The insulin a name stands for, or undefined for none, which a connector sends as "Unknown". */
function insulinNamed(name: string | null | undefined): string | undefined {
  const trimmed = name?.trim();
  return trimmed && trimmed !== "Unknown" ? trimmed.toLowerCase() : undefined;
}

/**
 * Whether a bolus with this insulin type is still of the insulin it is stored with, whose action
 * time it then keeps. A stored bolus that names no insulin has not changed insulin when the person
 * fills in its name.
 */
export function keepsInsulin(
  stored: Pick<Bolus, "insulinType" | "insulinContext">,
  insulinType: string | null | undefined
): boolean {
  if ((insulinType ?? "").trim() === (stored.insulinType ?? "").trim()) return true;
  const names = [stored.insulinType, stored.insulinContext?.insulinName]
    .map(insulinNamed)
    .filter((name) => name !== undefined);
  return names.length === 0 || names.some((name) => name === insulinNamed(insulinType));
}
