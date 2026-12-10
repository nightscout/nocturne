import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { signedOutLocals } from "#lib/test-utils/signed-out-locals.js";

const getPredictions = vi.fn();
let isShareHost = false;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signedOutLocals(isShareHost, "/"),
      apiClient: { predictions: { getPredictions } },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
}));

const predictions = await import("./predictions.remote");

const load = () =>
  (
    predictions.getPredictions as unknown as (props: object) => Promise<unknown>
  )({});

describe("getPredictions", () => {
  beforeEach(() => {
    isShareHost = false;
    getPredictions.mockReset();
  });
  afterEach(() => vi.restoreAllMocks());

  it("sends an expired session to sign in, returning to the page", async () => {
    getPredictions.mockRejectedValue({ status: 401 });

    await expect(load()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2F",
    });
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    getPredictions.mockRejectedValue({ status: 401 });

    const rejection = await load().catch((thrown: unknown) => thrown);

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });

  it("answers predictions that are not set up with nothing", async () => {
    getPredictions.mockRejectedValue({ status: 404 });

    await expect(load()).resolves.toBeNull();
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    getPredictions.mockRejectedValue({ status: 503 });

    await expect(load()).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
