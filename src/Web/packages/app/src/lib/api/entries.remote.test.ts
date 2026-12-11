import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const bolus = vi.fn();
const carbs = vi.fn();
const missing = () => Promise.reject({ status: 404 });
let isShareHost = false;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(isShareHost, "/"),
      apiClient: {
        bolus: { getById: bolus },
        carbIntake: { getById: carbs },
        bGCheck: { getById: missing },
        note: { getById: missing },
        deviceEvent: { getById: missing },
      },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
}));

const { getEntryByTreatmentId } = await import("./entries.remote");

const find = () =>
  (
    getEntryByTreatmentId as unknown as (args: {
      treatmentId: string;
    }) => Promise<unknown>
  )({
    treatmentId: "t1",
  });

describe("getEntryByTreatmentId", () => {
  beforeEach(() => {
    isShareHost = false;
    bolus.mockReset().mockImplementation(missing);
    carbs.mockReset().mockImplementation(missing);
  });
  afterEach(() => vi.restoreAllMocks());

  it("tries the next type when one has no such record", async () => {
    carbs.mockResolvedValue({ id: "t1" });

    await expect(find()).resolves.toEqual({
      kind: "carbs",
      data: { id: "t1" },
    });
  });

  it("sends an expired session to sign in, returning to the page, and stops looking", async () => {
    bolus.mockRejectedValue({ status: 401 });

    await expect(find()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2F",
    });
    expect(carbs).not.toHaveBeenCalled();
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    bolus.mockRejectedValue({ status: 401 });

    const rejection = await find().catch((thrown: unknown) => thrown);

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });
});
