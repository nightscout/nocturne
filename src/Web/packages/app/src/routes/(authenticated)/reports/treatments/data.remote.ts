/**
 * Remote functions for treatments report page. Data comes from V4 decomposed endpoints (boluses,
 * carb intakes, BG checks, notes, device events) and the state spans.
 */
import { z } from "zod";
import { getRequestEvent, form, command, query } from "$app/server";
import { invalid } from "@sveltejs/kit";
import {
  CreateBolusRequestSchema,
  UpdateBolusRequestSchema,
  CreateCarbIntakeRequestSchema,
  UpdateCarbIntakeRequestSchema,
  UpsertBGCheckRequestSchema,
  UpsertNoteRequestSchema,
  UpsertDeviceEventRequestSchema,
  CreateBasalInjectionRequestSchema,
  UpdateBasalInjectionRequestSchema,
} from "@nocturne/api-client/schemas";
import { DateRangeSchema, resolveReportRange } from "#lib/api/report-range.js";
import { readable } from "#lib/server/patient-timezone.js";
import type { LogCategoryId } from "#lib/constants/entry-categories.js";
import { entryNotDeleted } from "#lib/api/remote-messages.svelte.js";

/**
 * `withheld` names the kinds the viewer may not read. A public share is told so by the notes' own
 * mark, and is refused the state spans.
 */
async function fetchEntries(startDate: string, endDate: string) {
  const { apiClient } = getRequestEvent().locals;
  const [
    bolusResponse,
    carbResponse,
    bgCheckResponse,
    noteResponse,
    deviceEventResponse,
    basalInjectionResponse,
    overrideResponse,
    temporaryTargets,
  ] = await Promise.all([
    apiClient.bolus.getAll(startDate, endDate, 10000),
    apiClient.carbIntake.getAll(startDate, endDate, 10000),
    apiClient.bGCheck.getAll(startDate, endDate, 10000),
    apiClient.note.getAll(startDate, endDate, 10000),
    apiClient.deviceEvent.getAll(startDate, endDate, 10000),
    apiClient.basalInjection.getAll(startDate, endDate, 10000),
    readable(() => apiClient.stateSpans.getOverrides(startDate, endDate, 10000)),
    readable(() => apiClient.stateSpans.getTemporaryTargetRuns(startDate, endDate, 10000)),
  ]);

  return {
    boluses: bolusResponse.data ?? [],
    carbIntakes: carbResponse.data ?? [],
    bgChecks: bgCheckResponse.data ?? [],
    notes: noteResponse.data ?? [],
    deviceEvents: deviceEventResponse.data ?? [],
    basalInjections: basalInjectionResponse.data ?? [],
    overrides: overrideResponse?.data ?? [],
    temporaryTargets: temporaryTargets ?? [],
    withheld: (
      [
        ["note", noteResponse.withheld === true],
        ["override", overrideResponse === null],
        ["temporaryTarget", temporaryTargets === null],
      ] as const
    ).flatMap(([kind, leftOut]): LogCategoryId[] => (leftOut ? [kind] : [])),
  };
}

/**
 * Get all v4 entry types for the treatments page. Fetches boluses, carb intakes, BG checks, notes,
 * device events, basal injections, overrides and temporary targets in parallel.
 */
export const getTreatmentsData = query(DateRangeSchema.optional(), async (input) => {
  const { startDate, endDate, dayCount } = await resolveReportRange(input);
  const entries = await fetchEntries(startDate, endDate);

  return {
    ...entries,
    dateRange: {
      from: startDate,
      to: endDate,
      dayCount,
    },
  };
});

const LOG_KINDS = [
  "bolus",
  "carbs",
  "bgCheck",
  "note",
  "deviceEvent",
  "basalInjection",
  "override",
  "temporaryTarget",
] as const satisfies LogCategoryId[];

async function deleteRecord(
  { apiClient }: App.Locals,
  kind: LogCategoryId,
  id: string
): Promise<void> {
  switch (kind) {
    case "bolus":
      return apiClient.bolus.delete(id);
    case "carbs":
      return apiClient.carbIntake.delete(id);
    case "bgCheck":
      return apiClient.bGCheck.delete(id);
    case "note":
      return apiClient.note.delete(id);
    case "deviceEvent":
      return apiClient.deviceEvent.delete(id);
    case "basalInjection":
      return apiClient.basalInjection.delete(id);
    case "override":
    case "temporaryTarget":
      return apiClient.stateSpans.deleteStateSpan(id);
  }
}

/** Delete a single entry form (v4: dispatches to the correct endpoint by kind) */
export const deleteEntryForm = form(
  z.object({
    entryId: z.string().min(1),
    entryKind: z.enum(LOG_KINDS),
  }),
  async ({ entryId, entryKind }, issue) => {
    const { locals } = getRequestEvent();

    try {
      await deleteRecord(locals, entryKind, entryId);

      return {
        success: true,
        deletedEntryId: entryId,
      };
    } catch (error) {
      console.error("Error deleting entry:", error);
      invalid(issue.entryId(entryNotDeleted()));
    }
  }
);

/** Bulk delete entries command (v4: dispatches each item by kind) */
export const bulkDeleteEntries = command(
  z.array(
    z.object({
      id: z.string(),
      kind: z.enum(LOG_KINDS),
    })
  ),
  async (items) => {
    const { locals } = getRequestEvent();
    const deletedIds: string[] = [];
    const failedIds: string[] = [];

    for (const item of items) {
      try {
        await deleteRecord(locals, item.kind, item.id);
        deletedIds.push(item.id);
      } catch (err) {
        console.error(`Error deleting ${item.kind} ${item.id}:`, err);
        failedIds.push(item.id);
      }
    }

    if (failedIds.length > 0) {
      return {
        success: false,
        deletedEntryIds: deletedIds,
        failedEntryIds: failedIds,
      };
    }

    return {
      success: true,
      deletedEntryIds: deletedIds,
    };
  }
);

/**
 * Update a single entry (v4: dispatches to the correct endpoint by kind).
 *
 * Input is validated per kind against the backend-generated request schemas (the same schemas the
 * auto-generated per-kind remote forms use), so the payload is guaranteed to match the API contract
 * before dispatch. The caller maps the dialog's domain record onto the request DTO via
 * `toUpdateEntryInput`.
 */
export const updateEntry = command(
  z.discriminatedUnion("kind", [
    z.object({ kind: z.literal("bolus"), id: z.string().min(1), data: UpdateBolusRequestSchema }),
    z.object({
      kind: z.literal("carbs"),
      id: z.string().min(1),
      data: UpdateCarbIntakeRequestSchema,
    }),
    z.object({
      kind: z.literal("bgCheck"),
      id: z.string().min(1),
      data: UpsertBGCheckRequestSchema,
    }),
    z.object({ kind: z.literal("note"), id: z.string().min(1), data: UpsertNoteRequestSchema }),
    z.object({
      kind: z.literal("deviceEvent"),
      id: z.string().min(1),
      data: UpsertDeviceEventRequestSchema,
    }),
    z.object({
      kind: z.literal("basalInjection"),
      id: z.string().min(1),
      data: UpdateBasalInjectionRequestSchema,
    }),
  ]),
  async (input) => {
    const { apiClient } = getRequestEvent().locals;
    switch (input.kind) {
      case "bolus":
        return await apiClient.bolus.update(input.id, input.data);
      case "carbs":
        return await apiClient.carbIntake.update(input.id, input.data);
      case "bgCheck":
        return await apiClient.bGCheck.update(input.id, input.data);
      case "note":
        return await apiClient.note.update(input.id, input.data);
      case "deviceEvent":
        return await apiClient.deviceEvent.update(input.id, input.data);
      case "basalInjection":
        return await apiClient.basalInjection.update(input.id, input.data);
    }
  }
);

/**
 * Create a single entry (v4: dispatches to the correct endpoint by kind).
 *
 * Manual entry path for the treatments page. Most treatment kinds normally arrive from a connected
 * app, but long-acting (basal) injections have no upstream device, so a first-class manual create
 * flow is required. The same dispatcher handles every kind for consistency.
 *
 * Input is validated per kind against the backend-generated request schemas, so the payload matches
 * the API contract before dispatch. The caller maps the dialog's domain record onto the request DTO
 * via `toCreateEntryInput`.
 */
export const createEntry = command(
  z.discriminatedUnion("kind", [
    z.object({ kind: z.literal("bolus"), data: CreateBolusRequestSchema }),
    z.object({ kind: z.literal("carbs"), data: CreateCarbIntakeRequestSchema }),
    z.object({ kind: z.literal("bgCheck"), data: UpsertBGCheckRequestSchema }),
    z.object({ kind: z.literal("note"), data: UpsertNoteRequestSchema }),
    z.object({ kind: z.literal("deviceEvent"), data: UpsertDeviceEventRequestSchema }),
    z.object({ kind: z.literal("basalInjection"), data: CreateBasalInjectionRequestSchema }),
  ]),
  async (input) => {
    const { apiClient } = getRequestEvent().locals;
    switch (input.kind) {
      case "bolus":
        return await apiClient.bolus.create(input.data);
      case "carbs":
        return await apiClient.carbIntake.create(input.data);
      case "bgCheck":
        return await apiClient.bGCheck.create(input.data);
      case "note":
        return await apiClient.note.create(input.data);
      case "deviceEvent":
        return await apiClient.deviceEvent.create(input.data);
      case "basalInjection":
        return await apiClient.basalInjection.create(input.data);
    }
  }
);
