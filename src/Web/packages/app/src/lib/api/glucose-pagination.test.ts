import { describe, expect, it, vi } from "vitest";
import { fetchAllGlucose } from "./glucose-pagination";

type ApiClient = Parameters<typeof fetchAllGlucose>[0];

/** The API over `count` readings, which gives no more of them in one answer than it is asked for. */
const apiWith = (count: number) => {
  const readings = Array.from({ length: count }, (_, i) => ({ mills: i }));
  const getAll = vi.fn(async (_from: string, _to: string, limit: number, offset: number) => ({
    data: readings.slice(offset, offset + limit),
  }));
  return { getAll, client: { sensorGlucose: { getAll } } as unknown as ApiClient };
};

describe("fetchAllGlucose", () => {
  it.each([0, 9_999, 10_000, 25_000])(
    "gives each of the range's %s readings once, in order",
    async (count) => {
      const { client, getAll } = apiWith(count);

      const all = await fetchAllGlucose(client, "2026-01-01", "2026-04-01");

      expect(all.map((reading) => reading.mills)).toEqual(
        Array.from({ length: count }, (_, i) => i)
      );
      for (const [from, to] of getAll.mock.calls)
        expect([from, to]).toEqual(["2026-01-01", "2026-04-01"]);
    }
  );
});
