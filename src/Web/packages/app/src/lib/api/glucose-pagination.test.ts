import { describe, expect, it } from "vitest";
import { fetchAllGlucose } from "./glucose-pagination";

type ApiClient = Parameters<typeof fetchAllGlucose>[0];

/** The API over `count` readings, which gives no more of them in one answer than it is asked for. */
const apiWith = (count: number) => {
  const readings = Array.from({ length: count }, (_, i) => ({ mills: i }));
  return {
    sensorGlucose: {
      getAll: async (_from: string, _to: string, limit: number, offset: number) => ({
        data: readings.slice(offset, offset + limit),
      }),
    },
  } as unknown as ApiClient;
};

describe("fetchAllGlucose", () => {
  it.each([0, 9_999, 10_000, 25_000])("gives each of %s readings once, in order", async (count) => {
    const all = await fetchAllGlucose(apiWith(count), "2026-01-01", "2026-04-01");

    expect(all.map((reading) => reading.mills)).toEqual(Array.from({ length: count }, (_, i) => i));
  });
});
