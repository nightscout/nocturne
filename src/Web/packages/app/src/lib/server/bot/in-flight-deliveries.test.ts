import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { BotApiClient } from "@nocturne/bot";

function client() {
  const markFailed = vi.fn().mockResolvedValue(undefined);
  return {
    api: { alerts: { markFailed } } as unknown as BotApiClient,
    markFailed,
  };
}

function pending() {
  return Promise.withResolvers<void>();
}

describe("the deliveries a stop waits for", () => {
  let STOPPED_BEFORE_CONFIRMED: string;
  let drainDeliveries: typeof import("./in-flight-deliveries").drainDeliveries;
  let trackDelivery: typeof import("./in-flight-deliveries").trackDelivery;

  beforeEach(async () => {
    vi.resetModules();
    ({ STOPPED_BEFORE_CONFIRMED, drainDeliveries, trackDelivery } =
      await import("./in-flight-deliveries"));
    vi.useFakeTimers();
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("leaves a delivery that settles inside the wait alone, and does not wait out the rest of it", async () => {
    const { api, markFailed } = client();
    const work = pending();
    void trackDelivery("d-1", api, () => work.promise);

    let drained = false;
    const draining = drainDeliveries(5_000).then(() => (drained = true));
    await vi.advanceTimersByTimeAsync(1_000);
    expect(drained).toBe(false);
    work.resolve();
    await vi.advanceTimersByTimeAsync(0);
    await draining;

    expect(markFailed).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("makes the report of a known outcome once more, in place of the stop's failure", async () => {
    const { api, markFailed } = client();
    const report = vi.fn().mockResolvedValue(undefined);
    void trackDelivery("reporting", api, (onOutcome) => {
      onOutcome(report);
      return pending().promise;
    });

    const draining = drainDeliveries(5_000);
    await vi.advanceTimersByTimeAsync(5_000);
    await draining;

    expect(report).toHaveBeenCalledOnce();
    expect(markFailed).not.toHaveBeenCalled();
  });

  it("records a delivery still in flight at the wait as failed with the stop's error, and only that one", async () => {
    const { api, markFailed } = client();
    const stuck = pending();
    const quick = pending();
    void trackDelivery("stuck", api, () => stuck.promise);
    void trackDelivery("quick", api, () => quick.promise);

    const draining = drainDeliveries(5_000);
    await vi.advanceTimersByTimeAsync(1_000);
    quick.resolve();
    await vi.advanceTimersByTimeAsync(4_000);
    await draining;

    expect(markFailed).toHaveBeenCalledExactlyOnceWith("stuck", {
      error: STOPPED_BEFORE_CONFIRMED,
    });
  });

  it("does not mark a delivery failed that settled before the stop reached it", async () => {
    const { api, markFailed } = client();
    await trackDelivery("done", api, async () => {});

    await drainDeliveries(5_000);

    expect(markFailed).not.toHaveBeenCalled();
  });

  it("is empty once its deliveries have settled or been recorded: a second stop records nothing", async () => {
    const { api, markFailed } = client();
    const work = pending();
    const tracked = trackDelivery("d-1", api, () => work.promise);
    const draining = drainDeliveries(5_000);
    await vi.advanceTimersByTimeAsync(5_000);
    await draining;
    work.resolve();
    await tracked;
    markFailed.mockClear();

    await drainDeliveries(5_000);

    expect(markFailed).not.toHaveBeenCalled();
  });

  it("tracks a delivery until its work ends, whether the work resolves or the delivery was recorded failed meanwhile", async () => {
    const { api, markFailed } = client();
    const work = pending();
    const tracked = trackDelivery("d-1", api, () => work.promise);
    const draining = drainDeliveries(1_000);
    await vi.advanceTimersByTimeAsync(1_000);
    await draining;
    expect(markFailed).toHaveBeenCalledOnce();

    work.resolve();
    await tracked;
    await drainDeliveries(1_000);

    expect(markFailed).toHaveBeenCalledOnce();
  });

  it("keeps a delivery whose recording fails from stopping the others, or the stop", async () => {
    const { api, markFailed } = client();
    markFailed.mockRejectedValueOnce(new Error("API unreachable"));
    void trackDelivery("a", api, () => new Promise(() => {}));
    void trackDelivery("b", api, () => new Promise(() => {}));

    const draining = drainDeliveries(1_000);
    await vi.advanceTimersByTimeAsync(1_000);
    await expect(draining).resolves.toBeUndefined();

    expect(markFailed).toHaveBeenCalledTimes(2);
  });

  it("does not hold the stop past the recording bound when the API never answers", async () => {
    const { api, markFailed } = client();
    markFailed.mockReturnValue(new Promise(() => {}));
    void trackDelivery("a", api, () => new Promise(() => {}));

    let drained = false;
    const draining = drainDeliveries(1_000).then(() => (drained = true));
    await vi.advanceTimersByTimeAsync(1_000);
    expect(drained).toBe(false);
    await vi.advanceTimersByTimeAsync(2_000);
    await draining;

    expect(drained).toBe(true);
  });
});
