import {
  TreatmentLogCategory,
  type Bolus,
  type CarbIntake,
  type BGCheck,
  type Note,
  type DeviceEvent,
  type BasalInjection,
  type StateSpan,
} from "#lib/api/index.js";

export const ENTRY_CATEGORIES = {
  bolus: {
    id: "bolus" as const,
    icon: "syringe" as const,
    colorClass: "text-entry-bolus",
    badge: "entry-bolus" as const,
  },
  carbs: {
    id: "carbs" as const,
    icon: "utensils" as const,
    colorClass: "text-entry-carbs",
    badge: "entry-carbs" as const,
  },
  bgCheck: {
    id: "bgCheck" as const,
    icon: "droplet" as const,
    colorClass: "text-entry-bg-check",
    badge: "entry-bg-check" as const,
  },
  note: {
    id: "note" as const,
    icon: "file-text" as const,
    colorClass: "text-muted-foreground",
    badge: "secondary" as const,
  },
  deviceEvent: {
    id: "deviceEvent" as const,
    icon: "smartphone" as const,
    colorClass: "text-entry-device-event",
    badge: "entry-device-event" as const,
  },
  basalInjection: {
    id: "basalInjection" as const,
    icon: "syringe" as const,
    colorClass: "text-entry-basal-injection",
    badge: "entry-basal-injection" as const,
  },
} as const;

export type EntryCategoryId = keyof typeof ENTRY_CATEGORIES;

/**
 * The kinds the Treatment Log lists beside the entries: they can be deleted there, not added or
 * edited.
 */
export const SPAN_CATEGORIES = {
  override: {
    id: "override" as const,
    colorClass: "text-muted-foreground",
    badge: "secondary" as const,
  },
  temporaryTarget: {
    id: "temporaryTarget" as const,
    colorClass: "text-muted-foreground",
    badge: "secondary" as const,
  },
} as const;

export const LOG_CATEGORIES = { ...ENTRY_CATEGORIES, ...SPAN_CATEGORIES } as const;

export type LogCategoryId = keyof typeof LOG_CATEGORIES;

/**
 * The English category names the backend's `TreatmentLogFilter` puts in each record's search text.
 * Not display copy: the app shows `entryCategoryName`, and `categoriesNamed` finds a category by
 * it.
 */
// @wc-ignore
const CATEGORY_SEARCH_NAMES: Record<LogCategoryId, string> = {
  bolus: "Insulin",
  carbs: "Carbs",
  bgCheck: "BG checks",
  note: "Notes",
  deviceEvent: "Device events",
  basalInjection: "Long-acting injection",
  override: "Overrides",
  temporaryTarget: "Temporary targets",
};

/** Discriminated union for all v4 record types displayed in the entries table */
export type EntryRecord =
  | { kind: "bolus"; data: Bolus }
  | { kind: "carbs"; data: CarbIntake }
  | { kind: "bgCheck"; data: BGCheck }
  | { kind: "note"; data: Note }
  | { kind: "deviceEvent"; data: DeviceEvent }
  | { kind: "basalInjection"; data: BasalInjection };

export type SpanRecord = { kind: keyof typeof SPAN_CATEGORIES; data: StateSpan };

/** A row of the Treatment Log. */
export type LogRecord = EntryRecord | SpanRecord;

export function isEntryRecord(record: LogRecord): record is EntryRecord {
  return Object.hasOwn(ENTRY_CATEGORIES, record.kind);
}

/** Whether a span is the record an app sends to end a temporary target early. */
export function isTargetCancel(span: StateSpan): boolean {
  return span.state === "Cancelled";
}

/** When a record of the log was taken, or started. */
export function recordMills(record: LogRecord): number | undefined {
  return isEntryRecord(record) ? record.data.mills : record.data.startMills;
}

export function recordSource(record: LogRecord): string | undefined {
  return isEntryRecord(record) ? record.data.dataSource || record.data.app : record.data.source;
}

/** Get the category style for a record */
export function getEntryStyle(kind: LogCategoryId) {
  return LOG_CATEGORIES[kind];
}

/** Merge and sort multiple record types into a single timeline */
export function mergeEntryRecords(params: {
  boluses?: Bolus[];
  carbIntakes?: CarbIntake[];
  bgChecks?: BGCheck[];
  notes?: Note[];
  deviceEvents?: DeviceEvent[];
  basalInjections?: BasalInjection[];
}): EntryRecord[] {
  const records: EntryRecord[] = [
    ...(params.boluses ?? []).map((d) => ({ kind: "bolus" as const, data: d })),
    ...(params.carbIntakes ?? []).map((d) => ({ kind: "carbs" as const, data: d })),
    ...(params.bgChecks ?? []).map((d) => ({ kind: "bgCheck" as const, data: d })),
    ...(params.notes ?? []).map((d) => ({ kind: "note" as const, data: d })),
    ...(params.deviceEvents ?? []).map((d) => ({ kind: "deviceEvent" as const, data: d })),
    ...(params.basalInjections ?? []).map((d) => ({ kind: "basalInjection" as const, data: d })),
  ];
  return records.sort((a, b) => (b.data.mills ?? 0) - (a.data.mills ?? 0));
}

/** The Treatment Log's rows: the entries with the overrides and temporary targets among them. */
export function mergeLogRecords(
  entries: EntryRecord[],
  spans: { overrides?: StateSpan[]; temporaryTargets?: StateSpan[] }
): LogRecord[] {
  const records: LogRecord[] = [
    ...entries,
    ...(spans.overrides ?? []).map((data) => ({ kind: "override" as const, data })),
    ...(spans.temporaryTargets ?? []).map((data) => ({ kind: "temporaryTarget" as const, data })),
  ];
  return records.sort((a, b) => (recordMills(b) ?? 0) - (recordMills(a) ?? 0));
}

/** Count records by category */
export function countLogRecords(records: LogRecord[]): Record<LogCategoryFilter, number> {
  const counts = {
    all: records.length,
    bolus: 0,
    carbs: 0,
    bgCheck: 0,
    note: 0,
    deviceEvent: 0,
    basalInjection: 0,
    override: 0,
    temporaryTarget: 0,
  };
  for (const r of records) counts[r.kind]++;
  return counts;
}

export type LogCategoryFilter = LogCategoryId | "all";

/** The Treatment Log's filter: one category (or all) and a free-text search. */
export interface LogFilter {
  category: LogCategoryFilter;
  search: string;
  /** The categories whose shown name matches the search, which keeps all their records. */
  named?: readonly LogCategoryId[];
}

export function isLogCategoryFilter(value: string | null): value is LogCategoryFilter {
  return value === "all" || (value !== null && Object.hasOwn(LOG_CATEGORIES, value));
}

/** The backend's name for each filter category, for the Treatment Log stats endpoint. */
export const TREATMENT_LOG_CATEGORY: Record<LogCategoryFilter, TreatmentLogCategory> = {
  all: TreatmentLogCategory.All,
  bolus: TreatmentLogCategory.Bolus,
  carbs: TreatmentLogCategory.Carbs,
  bgCheck: TreatmentLogCategory.BgCheck,
  note: TreatmentLogCategory.Note,
  deviceEvent: TreatmentLogCategory.DeviceEvent,
  basalInjection: TreatmentLogCategory.BasalInjection,
  override: TreatmentLogCategory.Override,
  temporaryTarget: TreatmentLogCategory.TemporaryTarget,
};

/**
 * The rows a Treatment Log filter keeps. Mirrors the backend's `TreatmentLogFilter`, which selects
 * the records behind the stats card, so the rows and the card's figures cover the same records; a
 * change to one must be made to the other.
 */
export function filterLogRecords(records: LogRecord[], filter: LogFilter): LogRecord[] {
  let filtered = records;

  if (filter.category !== "all") {
    filtered = filtered.filter((r) => r.kind === filter.category);
  }

  const query = filter.search.trim().toLowerCase();
  if (query) {
    filtered = filtered.filter((r) => {
      if (filter.named?.includes(r.kind)) return true;
      const searchable: string[] = [CATEGORY_SEARCH_NAMES[r.kind]];

      switch (r.kind) {
        case "bolus":
          if (r.data.bolusType) searchable.push(r.data.bolusType);
          break;
        case "carbs":
          break;
        case "bgCheck":
          if (r.data.glucoseType) searchable.push(r.data.glucoseType);
          break;
        case "note":
          if (r.data.text) searchable.push(r.data.text);
          if (r.data.eventType) searchable.push(r.data.eventType);
          break;
        case "deviceEvent":
          if (r.data.eventType) searchable.push(r.data.eventType);
          if (r.data.notes) searchable.push(r.data.notes);
          break;
        case "basalInjection":
          if (r.data.insulinContext?.insulinName)
            searchable.push(r.data.insulinContext.insulinName);
          if (r.data.notes) searchable.push(r.data.notes);
          break;
        case "override":
        case "temporaryTarget":
          if (r.data.givenName) searchable.push(r.data.givenName);
          if (r.data.state) searchable.push(r.data.state);
          if (r.data.source) searchable.push(r.data.source);
          break;
      }

      if (isEntryRecord(r)) {
        if (r.data.dataSource) searchable.push(r.data.dataSource);
        if (r.data.app) searchable.push(r.data.app);
        if (r.data.device) searchable.push(r.data.device);
      }

      return searchable.join(" ").toLowerCase().includes(query);
    });
  }

  return filtered;
}
