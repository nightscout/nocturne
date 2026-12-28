import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const missing = () => Promise.reject({ status: 404 });
const KINDS = ["bolus", "carbIntake", "bGCheck", "note", "deviceEvent", "basalInjection"] as const;
const apiClient = Object.fromEntries(
  KINDS.map((kind) => [kind, { getById: vi.fn(), getAll: vi.fn() }])
) as Record<(typeof KINDS)[number], Record<"getById" | "getAll", ReturnType<typeof vi.fn>>>;
let isShareHost = false;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({ locals: { ...signInLocals(isShareHost, "/"), apiClient } }),
  query: (_schema: unknown, fn: unknown) => fn,
}));

const { getEntryByTreatmentId } = await import("./entries.remote");

const find = (treatmentId = "t1") =>
  (getEntryByTreatmentId as unknown as (args: { treatmentId: string }) => Promise<unknown>)({
    treatmentId,
  });

describe("getEntryByTreatmentId", () => {
  beforeEach(() => {
    isShareHost = false;
    for (const { getById, getAll } of Object.values(apiClient)) {
      getById.mockReset().mockImplementation(missing);
      getAll.mockReset().mockResolvedValue({ data: [] });
    }
  });
  afterEach(() => vi.restoreAllMocks());

  it("tries the next type when one has no such record", async () => {
    apiClient.carbIntake.getById.mockResolvedValue({ id: "t1" });

    await expect(find()).resolves.toEqual({
      entry: { kind: "carbs", data: { id: "t1" } },
      correlated: [],
    });
    expect(apiClient.bolus.getAll).not.toHaveBeenCalled();
  });

  it("passes over a type the caller may not read, and fails when a type cannot be read", async () => {
    apiClient.bolus.getById.mockRejectedValue({ status: 403 });
    apiClient.carbIntake.getById.mockRejectedValue({ status: 500 });

    await expect(find()).rejects.toMatchObject({ status: 500 });
  });

  it("answers null when no type has the record", async () => {
    await expect(find()).resolves.toBeNull();
  });

  describe("a part of a meal", () => {
    const mills = Date.parse("2026-10-18T12:00:00Z");
    const meal = { correlationId: "meal", mills };
    const parts = [
      { client: "bolus", record: { kind: "bolus", data: { id: "b1", insulin: 4, ...meal } } },
      { client: "carbIntake", record: { kind: "carbs", data: { id: "c1", carbs: 45, ...meal } } },
      {
        client: "basalInjection",
        record: { kind: "basalInjection", data: { id: "i1", units: 18, ...meal } },
      },
    ] as const;
    const records = parts.map(({ record }) => record);

    beforeEach(() => {
      for (const { client, record } of parts) {
        apiClient[client].getById.mockImplementation((id: string) =>
          id === record.data.id ? Promise.resolve(record.data) : missing()
        );
        apiClient[client].getAll.mockResolvedValue({
          data: [{ id: "other", mills }, { id: "x", mills, correlationId: "x" }, record.data],
        });
      }
    });

    it.each(records)("brings the others with $kind", async (entry) => {
      await expect(find(entry.data.id)).resolves.toEqual({
        entry,
        correlated: records.filter((record) => record !== entry),
      });
      for (const { getAll } of Object.values(apiClient)) {
        expect(getAll.mock.calls).toEqual([
          ["2026-10-18T00:00:00.000Z", "2026-10-19T00:00:00.000Z", 1000],
        ]);
      }
    });

    it("leaves out a kind the caller may not read", async () => {
      apiClient.deviceEvent.getAll.mockRejectedValue({ status: 403 });

      await expect(find("c1")).resolves.toMatchObject({ correlated: [{}, {}] });
    });

    it("sends a session that expires before the group is read to sign in", async () => {
      apiClient.note.getAll.mockRejectedValue({ status: 401 });

      await expect(find("b1")).rejects.toMatchObject({ status: 302 });
    });

    it("fails when a full page may have left a part out", async () => {
      apiClient.bolus.getAll.mockResolvedValue({ data: Array(1000).fill({ id: "x", mills }) });

      await expect(find("b1")).rejects.toThrow("Too many records");
    });

    it("fails when another part cannot be read, rather than showing the meal without it", async () => {
      apiClient.basalInjection.getAll.mockRejectedValue({ status: 500 });

      await expect(find("b1")).rejects.toMatchObject({ status: 500 });
    });
  });

  it("sends an expired session to sign in, returning to the page, and stops looking", async () => {
    apiClient.bolus.getById.mockRejectedValue({ status: 401 });

    await expect(find()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2F",
    });
    expect(apiClient.carbIntake.getById).not.toHaveBeenCalled();
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    apiClient.bolus.getById.mockRejectedValue({ status: 401 });

    const rejection = await find().catch((thrown: unknown) => thrown);

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });
});
