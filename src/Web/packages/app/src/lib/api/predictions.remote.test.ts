import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MissingTherapySetting } from "@nocturne/api-client";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const getPredictions = vi.fn();
const getStatus = vi.fn();
let isShareHost = false;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(isShareHost, "/"),
      apiClient: { predictions: { getPredictions, getStatus } },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
}));

const predictions = await import("./predictions.remote");

const load = () =>
  (predictions.getPredictions as unknown as (props: object) => Promise<unknown>)({});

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

describe("getPredictionStatus", () => {
  const status = () =>
    (predictions.getPredictionStatus as unknown as (props: object) => Promise<unknown>)({});

  beforeEach(() => getStatus.mockReset());

  it("passes on the setting whose absence turns the forecast off", async () => {
    getStatus.mockResolvedValue({
      available: true,
      source: "OrefWasm",
      missingSetting: MissingTherapySetting.Sensitivity,
    });

    await expect(status()).resolves.toEqual({
      available: true,
      source: "OrefWasm",
      missingSetting: MissingTherapySetting.Sensitivity,
    });
  });

  it("names no setting when none is missing", async () => {
    getStatus.mockResolvedValue({ available: true, source: "OrefWasm" });

    await expect(status()).resolves.toMatchObject({ available: true, missingSetting: null });
  });
});
