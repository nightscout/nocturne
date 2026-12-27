import { getRequestEvent, query } from "$app/server";
import { z } from "zod";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { errorStatus } from "#lib/forms/submit-error.js";

const treatmentIdSchema = z.object({
  treatmentId: z.string(),
});

/** How far from an entry the others of its group are looked for. */
const GROUP_REACH_MS = 12 * 60 * 60 * 1000;
/** The most records of one kind that the look reads. */
const GROUP_READ_LIMIT = 1000;

type Page<T> = Promise<{ data?: T[] }>;

/** How the API serves each kind: one record by its id, and those of a period. */
function readers({ apiClient }: App.Locals) {
  const reader = <R extends EntryRecord>(
    kind: R["kind"],
    client: {
      getById(id: string): Promise<R["data"]>;
      getAll(from: string, to: string, limit: number): Page<R["data"]>;
    }
  ) => {
    // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- `kind` and `data` come from one member of the union
    const recordOf = (data: R["data"]) => ({ kind, data }) as R;
    return {
      byId: async (id: string): Promise<EntryRecord> => recordOf(await client.getById(id)),
      between: async (from: string, to: string): Promise<EntryRecord[]> =>
        ((await client.getAll(from, to, GROUP_READ_LIMIT)).data ?? []).map(recordOf),
    };
  };
  return [
    reader<Extract<EntryRecord, { kind: "bolus" }>>("bolus", apiClient.bolus),
    reader<Extract<EntryRecord, { kind: "carbs" }>>("carbs", apiClient.carbIntake),
    reader<Extract<EntryRecord, { kind: "bgCheck" }>>("bgCheck", apiClient.bGCheck),
    reader<Extract<EntryRecord, { kind: "note" }>>("note", apiClient.note),
    reader<Extract<EntryRecord, { kind: "deviceEvent" }>>("deviceEvent", apiClient.deviceEvent),
    reader<Extract<EntryRecord, { kind: "basalInjection" }>>(
      "basalInjection",
      apiClient.basalInjection
    ),
  ];
}

/**
 * Look up a v4 entry record by treatmentId, trying each entity type sequentially, and the records
 * of its group with it. Returns null if no collection holds the record. Rejects when the group
 * cannot be read: a person who does not see a dose of it can record that dose again.
 */
export const getEntryByTreatmentId = query(
  treatmentIdSchema,
  async ({ treatmentId }): Promise<{ entry: EntryRecord; correlated: EntryRecord[] } | null> => {
    const { locals } = getRequestEvent();
    const kinds = readers(locals);

    for (const { byId } of kinds) {
      let entry: EntryRecord;
      try {
        entry = await byId(treatmentId);
      } catch (err) {
        if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
        // A 404 or other error means this type did not match, so try the next one.
        continue;
      }
      if (entry.data?.id) return { entry, correlated: await groupOf(entry, kinds) };
    }

    return null;
  }
);

async function groupOf(
  { data: { id, correlationId, mills } }: EntryRecord,
  kinds: ReturnType<typeof readers>
): Promise<EntryRecord[]> {
  if (!correlationId || mills === undefined) return [];
  const from = new Date(mills - GROUP_REACH_MS).toISOString();
  const to = new Date(mills + GROUP_REACH_MS).toISOString();
  const read = await Promise.all(
    kinds.map(({ between }) =>
      between(from, to).catch((err: unknown) => {
        // The caller may not read this kind.
        if (errorStatus(err) === 403) return [];
        throw err;
      })
    )
  );
  return read.flat().filter(({ data }) => data.correlationId === correlationId && data.id !== id);
}
