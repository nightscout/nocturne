import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { signedOutLocals } from "#lib/test-utils/signed-out-locals.js";

const list = vi.fn();
const getById = vi.fn();
let isShareHost = false;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signedOutLocals(isShareHost, "/clock/config/c1"),
      apiClient: { clockFaces: { list, getById } },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
}));

const { getByIdForEdit } = await import("./clockfaces.remote");

const load = () =>
  (getByIdForEdit as unknown as (id: string) => Promise<unknown>)("c1");

describe("getByIdForEdit", () => {
  beforeEach(() => {
    isShareHost = false;
    list.mockReset().mockResolvedValue([]);
    getById.mockReset();
  });
  afterEach(() => vi.restoreAllMocks());

  it("sends an expired session to sign in, returning to the page", async () => {
    getById.mockRejectedValue({ status: 401 });

    await expect(load()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Fclock%2Fconfig%2Fc1",
    });
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    getById.mockRejectedValue({ status: 401 });

    const rejection = await load().catch((thrown: unknown) => thrown);

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    getById.mockRejectedValue({ status: 503 });

    await expect(load()).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
