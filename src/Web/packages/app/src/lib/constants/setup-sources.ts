import {
  CONNECTOR_SOURCES,
  UPLOADER_SOURCES,
  type ConnectorId,
  type UploaderId,
} from "@nocturne/api-client/data-sources";

/*
 * What each source brings to Nocturne, and which one of several to use. The setup guide of the docs
 * and `/setup` both take it from here.
 */

export type SourceId = ConnectorId | UploaderId;
export type DataKind = "glucose" | "insulin" | "carbs";

/**
 * - `account`: a cloud account that Nocturne reads.
 * - `app`: an app that sends to Nocturne.
 * - `extra`: food, sleep, activity and other data beside glucose, insulin and carbs.
 * - `view`: a way to see glucose somewhere else.
 */
export type SourceRole = "account" | "app" | "extra" | "view";

export interface SourceFacts {
  readonly role: SourceRole;
  /** Which of glucose, insulin and carbs it brings to Nocturne. */
  readonly carries: readonly DataKind[];
  /** Its data comes in batches, hours late. */
  readonly late: boolean;
  /** Its service ends, and this is the source to use in its place. Only its history is worth a step. */
  readonly leadsTo?: SourceId;
}

/** Each other connector is an account, and each other uploader an app. */
const OTHER_ROLES: Partial<Record<SourceId, SourceRole>> = {
  myfitnesspal: "extra",
  googlehealth: "extra",
  oura: "extra",
  homeassistant: "view",
  prelude: "view",
};

const ENDING: Partial<Record<SourceId, SourceId>> = { mylife: "glooko" };

/** A connector that is this slow to go stale fetches in batches (`ConnectorRegistrationAttribute`). */
const BATCH_THRESHOLD_MINUTES = 180;

const DATA_TYPES: readonly { readonly kind: DataKind; readonly types: readonly string[] }[] = [
  { kind: "glucose", types: ["Glucose"] },
  { kind: "insulin", types: ["Boluses", "TempBasals"] },
  { kind: "carbs", types: ["CarbIntake"] },
];

/** An AID app uploads what it doses from. Another uploader is a CGM app. */
const UPLOADS = {
  AidSystem: ["glucose", "insulin", "carbs"],
  Cgm: ["glucose"],
  Uploader: ["glucose"],
} as const satisfies Record<string, readonly DataKind[]>;

const FACTS: ReadonlyMap<string, SourceFacts> = new Map<string, SourceFacts>([
  ...CONNECTOR_SOURCES.map(({ id, dataTypes, activeThresholdMinutes }) => {
    const role = OTHER_ROLES[id] ?? "account";
    const read: readonly string[] = dataTypes;
    // Only an account feeds the glucose and insulin chapters: an integration that declares no types
    // carries the attribute's default, glucose.
    const carries =
      role === "account"
        ? DATA_TYPES.filter(({ types }) => types.some((type) => read.includes(type)))
        : [];
    const late = activeThresholdMinutes >= BATCH_THRESHOLD_MINUTES;
    const leadsTo = ENDING[id];
    return [
      id,
      { role, carries: carries.map(({ kind }) => kind), late, ...(leadsTo && { leadsTo }) },
    ] as const;
  }),
  ...UPLOADER_SOURCES.map(({ id, category }) => {
    const role = OTHER_ROLES[id] ?? "app";
    return [id, { role, carries: role === "app" ? UPLOADS[category] : [], late: false }] as const;
  }),
]);

export function sourceFacts(id: SourceId): SourceFacts {
  return FACTS.get(id)!;
}

/** The facts of a source, or null for an id that is not one. */
export function findSourceFacts(id: string): SourceFacts | null {
  return FACTS.get(id) ?? null;
}

export interface DataPath<Id extends string> {
  readonly by: Id | null;
  readonly alternatives: readonly Id[];
}

/** One path for one kind of data: the first live candidate, else the first late one. */
export function onePath<Id extends string>(
  kind: DataKind,
  candidates: readonly Id[]
): DataPath<Id> {
  const able = candidates.filter((id) => findSourceFacts(id)?.carries.includes(kind));
  const by = able.find((id) => !findSourceFacts(id)?.late) ?? able[0] ?? null;
  return { by, alternatives: able.filter((id) => id !== by) };
}

/** The source that each kind of data comes from. */
export type DataPaths<Id extends string> = Readonly<Record<DataKind, Id | null>>;

/**
 * The source that already brings the data of `id`, or null when `id` has a part of its own.
 *
 * @param glucoseBy The source of glucose, or null while it is late and the person must still say
 *   what else brings it: until then it covers nothing
 */
export function coveredBy<Id extends string>(
  id: Id,
  paths: DataPaths<Id>,
  glucoseBy: Id | null
): Id | null {
  if (id === paths.glucose || id === paths.insulin || id === paths.carbs) return null;
  return findSourceFacts(id)?.carries.includes("insulin") ? paths.insulin : glucoseBy;
}
