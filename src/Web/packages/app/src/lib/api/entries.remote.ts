import { getRequestEvent, query } from "$app/server";
import { z } from "zod";
import type { EntryCategoryId, EntryRecord } from "#lib/constants/entry-categories.js";
import { errorStatus } from "#lib/forms/submit-error.js";

const entryIdSchema = z.object({
  id: z.string(),
});

const entryRefSchema = z.object({
  kind: z.enum(["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"]),
  id: z.string(),
});

/** How far from an entry the others of its group are looked for. */
const GROUP_REACH_MS = 12 * 60 * 60 * 1000;
/** The most records of one kind that the look reads. */
const GROUP_READ_LIMIT = 1000;

/** The caller may not read the kind, or it has no such record. */
const NOT_READABLE: readonly (number | undefined)[] = [403, 404];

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
  return {
    bolus: reader<Extract<EntryRecord, { kind: "bolus" }>>("bolus", apiClient.bolus),
    carbs: reader<Extract<EntryRecord, { kind: "carbs" }>>("carbs", apiClient.carbIntake),
    bgCheck: reader<Extract<EntryRecord, { kind: "bgCheck" }>>("bgCheck", apiClient.bGCheck),
    note: reader<Extract<EntryRecord, { kind: "note" }>>("note", apiClient.note),
    deviceEvent: reader<Extract<EntryRecord, { kind: "deviceEvent" }>>(
      "deviceEvent",
      apiClient.deviceEvent
    ),
    basalInjection: reader<Extract<EntryRecord, { kind: "basalInjection" }>>(
      "basalInjection",
      apiClient.basalInjection
    ),
  } satisfies Record<EntryCategoryId, unknown>;
}

/**
 * Look up a v4 entry record by its id, trying each entity type sequentially, and the records of its
 * group with it. Returns null if no collection holds the record. Rejects when the record or its
 * whole group cannot be read.
 */
export const getEntryById = query(
  entryIdSchema,
  async ({ id }): Promise<{ entry: EntryRecord; correlated: EntryRecord[] } | null> => {
    const { locals } = getRequestEvent();
    const kinds = Object.values(readers(locals));

    for (const { byId } of kinds) {
      let entry: EntryRecord;
      try {
        entry = await byId(id);
      } catch (err) {
        if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
        // Another kind can hold the id: this one has none, or the caller may not read it.
        if (NOT_READABLE.includes(errorStatus(err))) continue;
        throw err;
      }
      if (entry.data?.id) return { entry, correlated: await groupOf(entry, kinds, locals) };
    }

    return null;
  }
);

/**
 * The records of known kinds and ids, in the order asked for, without those the caller cannot read.
 * Rejects when one of them fails to load.
 */
export const getEntries = query(
  z.object({ refs: z.array(entryRefSchema).max(100) }),
  async ({ refs }): Promise<EntryRecord[]> => {
    const { locals } = getRequestEvent();
    const kinds = readers(locals);
    const read = await Promise.all(
      refs.map(({ kind, id }) =>
        kinds[kind].byId(id).catch((err: unknown) => {
          if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
          if (NOT_READABLE.includes(errorStatus(err))) return null;
          throw err;
        })
      )
    );
    return read.filter((entry) => entry !== null);
  }
);

async function groupOf(
  { data: { id, correlationId, mills } }: EntryRecord,
  kinds: ReturnType<typeof readers>[EntryCategoryId][],
  locals: App.Locals
): Promise<EntryRecord[]> {
  if (!correlationId || mills === undefined) return [];
  const from = new Date(mills - GROUP_REACH_MS).toISOString();
  const to = new Date(mills + GROUP_REACH_MS).toISOString();
  const read = await Promise.all(
    kinds.map(({ between }) =>
      between(from, to).catch((err: unknown) => {
        if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
        // The caller may not read this kind.
        if (errorStatus(err) === 403) return [];
        throw err;
      })
    )
  );
  if (read.some((page) => page.length >= GROUP_READ_LIMIT)) {
    throw new Error("Too many records near the entry to find all of its group");
  }
  return read.flat().filter(({ data }) => data.correlationId === correlationId && data.id !== id);
}
