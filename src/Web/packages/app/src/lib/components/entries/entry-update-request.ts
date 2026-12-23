/**
 * The update request of a stored entry. The v4 update endpoints replace the record with the
 * request, so a field left out is cleared: every dialog that edits an entry builds its request
 * here, from the whole stored record with the person's changes laid over it. A field they cleared
 * is empty in that record, and is left out.
 */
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

/** The request fields whose stored value the server keeps when an update leaves them out. */
export const KEPT_BY_SERVER = {
  bolus: ["correlationId", "patientDeviceId"],
  carbs: ["correlationId"],
  bgCheck: ["syncIdentifier"],
  note: ["syncIdentifier"],
  deviceEvent: ["patientDeviceId", "syncIdentifier"],
  basalInjection: ["correlationId"],
} as const satisfies { [K in EntryCategoryId]: readonly (keyof Requests[K])[] };

/** The other fields, none optional: one added to a request does not compile until it is mapped. */
type UpdateRequest<K extends EntryCategoryId> = {
  [F in Exclude<keyof Requests[K], (typeof KEPT_BY_SERVER)[K][number]>]: Requests[K][F];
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
  basalInjection: (data: BasalInjection): UpdateRequest<"basalInjection"> => ({
    ...header(data),
    patientInsulinId: data.insulinContext?.patientInsulinId,
    units: data.units,
    notes: data.notes || undefined,
  }),
};
